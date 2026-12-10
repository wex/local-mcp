using System.Data;
using System.Globalization;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using ColumnInfo = LocalMcp.Core.Contracts.ColumnInfo;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// A session's DuckDB workspace (WP 2A): one directory under <c>AppPaths.WorkspacesDirectory</c>
/// holding <c>workspace.duckdb</c> and the spill directory. See <see cref="DuckDbEngine"/> for
/// how file access is kept away from agent SQL.
/// </summary>
/// <remarks>
/// <para>Calls are serialised by one gate: DuckDB work runs on a single connection, and an
/// import or export closes and reopens the database. A table writer holds the gate from
/// <see cref="CreateTableAsync"/> until it completes or is disposed, so a long
/// <c>workspace_load</c> makes other calls of the same session wait; their timeout counts the
/// wait.</para>
/// <para>The connection stays open between calls, so an agent's TEMP tables, <c>USE</c> and
/// <c>search_path</c> last for the session, but not across an import or export (the instance
/// is reopened). App SQL always names the <c>workspace</c> catalog.</para>
/// <para>Size cap: the file (and its WAL) may not grow beyond
/// <see cref="WorkspaceOptions.MaxBytesPerWorkspace"/> (<c>SizeGuard</c>).
/// A running statement is polled and interrupted; agent statements run in a transaction that
/// is rolled back when the cap is hit. Rows a statement keeps in memory until COMMIT (less
/// than one DuckDB row group per table) can overshoot the cap once; after that, anything that
/// grows the file fails until tables are dropped.</para>
/// <para>Multiple statements: the SQL lexer with the PostgreSQL dialect (DuckDB's parser
/// derives from PostgreSQL's, with the same literals, dollar quoting and nested comments)
/// rejects them before DuckDB sees the text and rewrites <c>?</c> to <c>$1</c>, <c>$2</c>, ...</para>
/// </remarks>
internal sealed partial class DuckDbWorkspace : IWorkspace, IAsyncDisposable
{
    /// <summary>The longest delay a <see cref="CancellationTokenSource"/> timer accepts.</summary>
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly WorkspaceOptions _options;
    private readonly WorkspaceEngineSettings _settings;
    private readonly ISqlPreparer _preparer;
    private readonly IPauseState _pause;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private DuckDBConnection? _connection;
    private bool _fileMode;
    private bool _disposed;

    private DuckDbWorkspace(string sessionId, string directory, WorkspaceOptions options, WorkspaceEngineSettings settings, ISqlPreparer preparer, IPauseState pause, TimeProvider time)
    {
        SessionId = sessionId;
        Directory = directory;
        DatabasePath = Path.Combine(directory, DuckDbSql.FileName);
        TempDirectory = Path.Combine(directory, "tmp");
        _options = options;
        _settings = settings;
        _preparer = preparer;
        _pause = pause;
        _time = time;
    }

    public string SessionId { get; }

    /// <summary>The workspace's own directory; deleting it removes everything.</summary>
    public string Directory { get; }

    public string DatabasePath { get; }

    public string TempDirectory { get; }

    public long SizeBytes => FileLength(DatabasePath) + FileLength(DatabasePath + ".wal");

    internal WorkspaceOptions Options => _options;

    internal WorkspaceEngineSettings Settings => _settings;

    internal TimeProvider Time => _time;

    /// <summary>Cancelled when the workspace is being closed.</summary>
    internal CancellationToken Lifetime => _lifetime.Token;

    public static async Task<DuckDbWorkspace> CreateAsync(
        string sessionId,
        string directory,
        WorkspaceOptions options,
        WorkspaceEngineSettings settings,
        ISqlPreparer preparer,
        IPauseState pause,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var workspace = new DuckDbWorkspace(sessionId, directory, options, settings, preparer, pause, time);
        System.IO.Directory.CreateDirectory(directory);
        await Task.Run(() => workspace.AgentConnection(), cancellationToken).ConfigureAwait(false);
        return workspace;
    }

    public Task<IReadOnlyList<WorkspaceTableInfo>> ListTablesAsync(CancellationToken cancellationToken) =>
        RunAsync(
            _options.QueryLimits.Timeout,
            "listing the tables",
            ctx =>
            {
                var connection = AgentConnection();
                return (IReadOnlyList<WorkspaceTableInfo>)BaseTables(connection, DuckDbSql.Catalog)
                    .Select(n => DescribeTable(connection, n.Schema, n.Name, ctx.Token))
                    .ToList();
            },
            cancellationToken);

    public Task<QueryResult> QueryAsync(string sql, IReadOnlyList<object?> parameters, RequestedLimits? limits, CancellationToken cancellationToken)
    {
        parameters ??= [];
        var prepared = Prepare(sql, parameters);
        var effective = _options.QueryLimits.LowerTo(limits);
        var effect = StatementEffects.Classify(prepared.Text);
        var started = _time.GetTimestamp();

        return RunAsync(
            effective.Timeout,
            "the query",
            ctx =>
            {
                var connection = AgentConnection();
                var before = BeforeAgentStatement(connection, effect);
                try
                {
                    return InAgentTransaction(connection, ctx, () =>
                    {
                        using var command = CreateCommand(connection, prepared.Text, parameters);
                        command.UseStreamingMode = true;
                        using var registration = ctx.Token.Register(command.Cancel);
                        using var reader = command.ExecuteReader();
                        var (columns, rows, truncated) = ReadRows(reader, effective);
                        return new QueryResult(columns, rows, rows.Count, truncated, ElapsedMs(started));
                    });
                }
                finally
                {
                    AfterAgentStatement(before, effect);
                }
            },
            cancellationToken);
    }

    public Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, CancellationToken cancellationToken) =>
        CreateTableAsync(table, columns, replace, TableOrigin.Unknown, cancellationToken);

    public Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, SourceProfile source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateTableAsync(table, columns, replace, TableOrigin.From(source), cancellationToken);
    }

    private async Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, TableOrigin origin, CancellationToken cancellationToken)
    {
        RequireTableName(table);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, "A table needs at least one column.");
        }

        var specs = columns.Select(AppendColumn.From).ToList();
        var duplicate = specs.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"Column name '{duplicate.Key}' is used more than once (names are case-insensitive).");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw Closed(e);
        }

        try
        {
            if (_disposed)
            {
                throw Closed(null);
            }

            return await Task.Run(
                () =>
                {
                    try
                    {
                        var connection = AgentConnection();
                        CheckReplace(connection, table, replace);
                        return (IWorkspaceTableWriter)WorkspaceTableWriter.Start(this, connection, table, specs, replace, origin);
                    }
                    catch (DuckDBException e)
                    {
                        throw new LocalMcpException(ErrorCode.QueryError, e.Message, e);
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    public Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken)
    {
        RequireTableName(table);
        ArgumentNullException.ThrowIfNull(file);
        var reader = format switch
        {
            FileFormat.Csv => "read_csv",
            FileFormat.Parquet => "read_parquet",
            _ => throw new LocalMcpException(ErrorCode.Usage, "The format must be csv or parquet."),
        };

        return RunAsync(
            _options.FileTimeout,
            "the import",
            ctx =>
            {
                var agent = AgentConnection();
                CheckReplace(agent, table, replace);
                var staging = DuckDbSql.NewStagingName("import");
                var guard = CreateSizeGuard(agent);
                var connection = FileConnection([file.FullPath]);
                try
                {
                    using var monitor = SizeMonitor.Start(this, guard, ctx.SizeExceeded);

                    // App-built SQL; the path is the one ISharedFolders resolved for this call, and
                    // the reader is named with its catalog so no agent macro can stand in for it.
                    ExecuteCancellable(connection, ctx, $"CREATE TABLE {DuckDbSql.MainTable(staging)} AS SELECT * FROM {DuckDbSql.System}{reader}({DuckDbSql.Literal(file.FullPath)})");
                }
                catch
                {
                    DropQuietly(connection, staging);
                    CloseConnection();
                    throw;
                }

                // Back to agent mode before anything else touches the catalog.
                CloseConnection();
                agent = AgentConnection();
                try
                {
                    if (guard.Exceeded(SizeBytes))
                    {
                        throw LimitExceeded();
                    }

                    Publish(agent, staging, table, replace);
                    RecordOrigin("main", table, TableOrigin.Unknown);
                    return DescribeTable(agent, "main", table, ctx.Token);
                }
                catch
                {
                    DropQuietly(agent, staging);
                    throw;
                }
            },
            cancellationToken,
            Redactions(file.FullPath, AgentPath(file, Path.GetFullPath(file.FullPath)), file.Folder.Path, file.Folder.Name));
    }

    public Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, CancellationToken cancellationToken)
    {
        parameters ??= [];
        ArgumentNullException.ThrowIfNull(file);
        var options = format switch
        {
            FileFormat.Csv => "FORMAT csv, HEADER true",
            FileFormat.Parquet => "FORMAT parquet",
            _ => throw new LocalMcpException(ErrorCode.Usage, "The format must be csv or parquet."),
        };

        var prepared = Prepare(sql, parameters);
        var started = _time.GetTimestamp();
        var target = Path.GetFullPath(file.FullPath);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        return RunAsync(
            _options.FileTimeout,
            "the export",
            ctx =>
            {
                var staging = DuckDbSql.NewStagingName("export");
                try
                {
                    // 1. The agent's query runs in agent mode, into a staging table.
                    var agent = AgentConnection();
                    var guard = CreateSizeGuard(agent);
                    using (var monitor = SizeMonitor.Start(this, guard, ctx.SizeExceeded))
                    {
                        using var command = CreateCommand(agent, $"CREATE TABLE {DuckDbSql.MainTable(staging)} AS {prepared.Text}", parameters);
                        using var registration = ctx.Token.Register(command.Cancel);
                        command.ExecuteNonQuery();
                    }

                    if (guard.Exceeded(SizeBytes))
                    {
                        throw LimitExceeded();
                    }

                    var rows = CountRows(agent, "main", staging);

                    // 2. Only app-built SQL runs with access to the one temporary file.
                    var connection = FileConnection([temp]);
                    ExecuteCancellable(connection, ctx, $"COPY {DuckDbSql.MainTable(staging)} TO {DuckDbSql.Literal(temp)} ({options})");
                    DropQuietly(connection, staging);
                    CloseConnection();

                    try
                    {
                        // Replace an existing file only when the resolver saw it and the agent asked.
                        File.Move(temp, target, overwrite: file.Overwrite);
                    }
                    catch (IOException) when (!file.Overwrite && File.Exists(target))
                    {
                        throw new LocalMcpException(
                            ErrorCode.Usage,
                            $"'{AgentPath(file, target)}' was created by someone else while the export ran. Ask to overwrite it, or choose another name.");
                    }

                    return new ExportResult(AgentPath(file, target), format, rows, FileLength(target), ElapsedMs(started));
                }
                catch
                {
                    TryDelete(temp);
                    var connection = _connection;
                    if (connection is null)
                    {
                        try
                        {
                            connection = AgentConnection();
                        }
                        catch (DuckDBException)
                        {
                            // Opening failed as well; the staging table goes with the workspace.
                        }
                    }

                    if (connection is not null)
                    {
                        DropQuietly(connection, staging);
                    }

                    throw;
                }
            },
            cancellationToken,
            Redactions(temp, AgentPath(file, target), target, AgentPath(file, target), file.Folder.Path, file.Folder.Name));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            CloseConnection();
        }
        finally
        {
            _gate.Release();
        }

        // _lifetime and _gate stay undisposed (they hold no timer or handle): a call racing with
        // the close must still be able to read the token and fail with CANCELLED.
    }

    /// <summary>Called by the table writer when it completes or is disposed.</summary>
    internal void ReleaseWriter() => _gate.Release();

    /// <summary>
    /// The size rule for a call that may grow the workspace. When the file is already above the
    /// cap, a checkpoint first moves the WAL into freed blocks, so the agent can get back under
    /// the cap by dropping tables.
    /// </summary>
    internal SizeGuard CreateSizeGuard(DuckDBConnection? connection)
    {
        if (connection is not null && SizeBytes > _options.MaxBytesPerWorkspace)
        {
            TryExecute(connection, "CHECKPOINT");
        }

        return new SizeGuard(_options.MaxBytesPerWorkspace, SizeBytes);
    }

    internal static LocalMcpException Closed(Exception? inner) =>
        new(ErrorCode.Cancelled, "The session's workspace was closed.", inner);

    internal static LocalMcpException LimitExceeded(Exception? inner = null) => new(
        ErrorCode.LimitExceeded,
        "The workspace reached its size limit set in the app. Drop tables you no longer need (DROP TABLE name) or load fewer rows.",
        inner);

    /// <summary>Name, columns and exact row count of one table, read in agent or file mode.</summary>
    internal static WorkspaceTableInfo DescribeTable(DuckDBConnection connection, string schema, string table, CancellationToken token)
    {
        // Built-in functions only, named with their catalog (DuckDbSql.System); the table name is
        // matched case-insensitively here rather than with lower(), which a macro could replace.
        var columns = new List<ColumnInfo>();
        string? name = null;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT table_name, column_name, data_type FROM {DuckDbSql.System}duckdb_columns() WHERE database_name = $1 AND schema_name = $2 ORDER BY table_name, column_index";
            command.Parameters.Add(new DuckDBParameter(DuckDbSql.Catalog));
            command.Parameters.Add(new DuckDBParameter(schema));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var tableName = reader.GetString(0);
                if (string.Equals(tableName, table, StringComparison.OrdinalIgnoreCase))
                {
                    name = tableName;
                    columns.Add(new ColumnInfo(reader.GetString(1), reader.GetString(2).ToUpperInvariant()));
                }
            }
        }

        name ??= table;
        var rows = CountRows(connection, schema, name, token);
        var display = string.Equals(schema, "main", StringComparison.Ordinal) ? name : schema + "." + name;
        return new WorkspaceTableInfo(display, columns, rows);
    }

    /// <summary>Exact row count of a workspace table.</summary>
    internal static long CountRows(DuckDBConnection connection, string schema, string table, CancellationToken token = default)
    {
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // Identifiers come from the catalog and are quoted.
        command.CommandText = $"SELECT {DuckDbSql.System}count_star() FROM {DuckDbSql.Table(schema, table)}";
#pragma warning restore CA2100
        using var registration = token.Register(command.Cancel);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The base tables of an attached catalog (schema, name, the CREATE statement DuckDB keeps),
    /// without the app's staging tables, ordered by schema and name.
    /// </summary>
    internal static List<(string Schema, string Name, string? Sql)> BaseTables(DuckDBConnection connection, string catalog)
    {
        var tables = new List<(string Schema, string Name, string? Sql)>();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT schema_name, table_name, sql FROM {DuckDbSql.System}duckdb_tables() WHERE database_name = $1 AND NOT temporary ORDER BY schema_name, table_name";
        command.Parameters.Add(new DuckDBParameter(catalog));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(1);
            if (!name.StartsWith(DuckDbSql.StagingPrefix, StringComparison.OrdinalIgnoreCase))
            {
                tables.Add((reader.GetString(0), name, reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        return tables;
    }

    /// <summary>
    /// Replaces or creates <paramref name="table"/> from <paramref name="staging"/> in one
    /// transaction. The caller holds the gate and has checked the replace rule.
    /// </summary>
    internal static void Publish(DuckDBConnection connection, string staging, string table, bool replace) =>
        PublishAll(connection, [("main", staging, table)], replace);

    /// <summary>
    /// Renames each staging table to its final name in one transaction, dropping an existing
    /// table or view of that name first when <paramref name="replace"/>. The caller holds the
    /// gate and has checked the replace rule.
    /// </summary>
    internal static void PublishAll(DuckDBConnection connection, IReadOnlyList<(string Schema, string Staging, string Table)> tables, bool replace)
    {
        DuckDbSql.Execute(connection, "BEGIN TRANSACTION");
        try
        {
            foreach (var (schema, staging, table) in tables)
            {
                if (replace && Existing(connection, schema, table) is { } existing)
                {
                    DuckDbSql.Execute(connection, $"DROP {existing.Kind} {DuckDbSql.Table(schema, existing.Name)}");
                }

                DuckDbSql.Execute(connection, $"ALTER TABLE {DuckDbSql.Table(schema, staging)} RENAME TO {DuckDbSql.Identifier(table)}");
            }

            DuckDbSql.Execute(connection, "COMMIT");
        }
        catch
        {
            TryExecute(connection, "ROLLBACK");
            throw;
        }
    }

    internal static void DropQuietly(DuckDBConnection connection, string staging) =>
        DropQuietly(connection, "main", staging);

    internal static void DropQuietly(DuckDBConnection connection, string schema, string staging) =>
        TryExecute(connection, "DROP TABLE IF EXISTS " + DuckDbSql.Table(schema, staging));

    /// <summary>
    /// The table or view named <paramref name="table"/> (case-insensitively) in a schema of the
    /// workspace: its kind (<c>TABLE</c> or <c>VIEW</c>) and its name as stored, or null.
    /// </summary>
    internal static (string Kind, string Name)? Existing(DuckDBConnection connection, string schema, string table)
    {
        foreach (var (kind, sql) in new[]
        {
            ("TABLE", $"SELECT table_name FROM {DuckDbSql.System}duckdb_tables() WHERE database_name = $1 AND schema_name = $2 AND NOT temporary"),
            ("VIEW", $"SELECT view_name FROM {DuckDbSql.System}duckdb_views() WHERE database_name = $1 AND schema_name = $2 AND NOT temporary AND NOT internal"),
        })
        {
            using var command = connection.CreateCommand();
#pragma warning disable CA2100 // App-built SQL with bound values.
            command.CommandText = sql;
#pragma warning restore CA2100
            command.Parameters.Add(new DuckDBParameter(DuckDbSql.Catalog));
            command.Parameters.Add(new DuckDBParameter(schema));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(0);
                if (string.Equals(name, table, StringComparison.OrdinalIgnoreCase))
                {
                    return (kind, name);
                }
            }
        }

        return null;
    }

    /// <summary>The agent-mode connection, opened (or reopened after file mode) on demand. Caller holds the gate.</summary>
    private DuckDBConnection AgentConnection()
    {
        if (_connection is { } open && !_fileMode)
        {
            return open;
        }

        CloseConnection();
        _connection = DuckDbEngine.OpenAgentMode(DatabasePath, TempDirectory, _options.MaxBytesPerWorkspace, _settings);
        _fileMode = false;
        return _connection;
    }

    /// <summary>A file-mode connection for exactly <paramref name="paths"/>. Caller holds the gate and closes it.</summary>
    private DuckDBConnection FileConnection(IReadOnlyList<string> paths)
    {
        CloseConnection();
        _connection = DuckDbEngine.OpenFileMode(DatabasePath, TempDirectory, _options.MaxBytesPerWorkspace, _settings, paths);
        _fileMode = true;
        return _connection;
    }

    private void CloseConnection()
    {
        var connection = _connection;
        _connection = null;
        _fileMode = false;
        if (connection is not null)
        {
            // A broken instance is never closed (DuckDbEngine.CloseSafely); its directory is
            // removed by the next start's orphan clean-up.
            DuckDbEngine.CloseSafely(connection);
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> on the thread pool under the gate, the timeout, the caller's
    /// token, the pause switch and the workspace's lifetime, and maps failures to
    /// <see cref="LocalMcpException"/>.
    /// </summary>
    /// <param name="redactions">
    /// Absolute paths a DuckDB error message may contain, each with the text the agent sees
    /// instead. The workspace's own directory is always replaced.
    /// </param>
    /// <param name="sizeError">The error when the size monitor stops the call; the workspace size cap by default.</param>
    private async Task<T> RunAsync<T>(
        TimeSpan timeout,
        string what,
        Func<OperationContext, T> body,
        CancellationToken cancellationToken,
        IReadOnlyList<(string Path, string Display)>? redactions = null,
        Func<Exception, LocalMcpException>? sizeError = null)
    {
        var pauseToken = _pause.RunningToken;
        using var timeoutSource = timeout < MaxTimerDelay ? new CancellationTokenSource(timeout, _time) : new CancellationTokenSource();
        using var sizeSource = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token, pauseToken, sizeSource.Token, _lifetime.Token);
        var acquired = false;
        try
        {
            await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => body(new OperationContext(sizeSource, linked.Token)), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (linked.IsCancellationRequested && ex is not LocalMcpException)
        {
            // DuckDB reports an interrupted statement as OperationCanceledException or as an
            // "INTERRUPT" error; what matters is which token caused it.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The call was cancelled.", ex, cancellationToken);
            }

            if (pauseToken.IsCancellationRequested)
            {
                throw new LocalMcpException(ErrorCode.Paused, "The user paused the server; the workspace statement was cancelled.", ex);
            }

            if (sizeSource.IsCancellationRequested)
            {
                throw sizeError?.Invoke(ex) ?? LimitExceeded(ex);
            }

            if (_lifetime.IsCancellationRequested)
            {
                throw Closed(ex);
            }

            var seconds = timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            throw new LocalMcpException(
                ErrorCode.Timeout,
                acquired
                    ? $"{Capitalize(what)} did not finish within {seconds} s."
                    : $"The workspace was busy with another call of this session (for example a workspace_load) for {seconds} s; {what} did not start.",
                ex);
        }
        catch (DuckDBException ex)
        {
            throw new LocalMcpException(ErrorCode.QueryError, Redact(ex.Message, redactions), ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw Closed(ex);
        }
        finally
        {
            if (acquired)
            {
                _gate.Release();
            }
        }
    }

    /// <summary>
    /// Runs one agent statement in a transaction with the size monitor; rolls back and fails
    /// with <see cref="ErrorCode.LimitExceeded"/> when the statement grew the file past the cap.
    /// </summary>
    private T InAgentTransaction<T>(DuckDBConnection connection, OperationContext ctx, Func<T> statement)
    {
        var guard = CreateSizeGuard(connection);
        DuckDbSql.Execute(connection, "BEGIN TRANSACTION");
        var finished = false;
        try
        {
            T result;
            using (SizeMonitor.Start(this, guard, ctx.SizeExceeded))
            {
                result = statement();
            }

            if (guard.Exceeded(SizeBytes))
            {
                throw LimitExceeded();
            }

            Commit(connection);
            finished = true;
            return result;
        }
        finally
        {
            if (!finished)
            {
                TryExecute(connection, "ROLLBACK");
            }
        }
    }

    /// <summary>Commits, ignoring "no transaction is active" (the agent's statement was itself COMMIT or ROLLBACK).</summary>
    private static void Commit(DuckDBConnection connection)
    {
        try
        {
            DuckDbSql.Execute(connection, "COMMIT");
        }
        catch (DuckDBException e) when (e.Message.Contains("no transaction is active", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    private static void ExecuteCancellable(DuckDBConnection connection, OperationContext ctx, string sql)
    {
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // App-built SQL; identifiers and literals quoted by DuckDbSql.
        command.CommandText = sql;
#pragma warning restore CA2100
        using var registration = ctx.Token.Register(command.Cancel);
        command.ExecuteNonQuery();
    }

    private static DuckDBCommand CreateCommand(DuckDBConnection connection, string sql, IReadOnlyList<object?> parameters)
    {
        var command = connection.CreateCommand();
#pragma warning disable CA2100 // Agent SQL is the point of the workspace; it runs in agent mode only and values are bound.
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var value in parameters)
        {
            command.Parameters.Add(new DuckDBParameter(value ?? DBNull.Value));
        }

        return command;
    }

    private PreparedSql Prepare(string sql, IReadOnlyList<object?> parameters)
    {
        // DuckDB's parser comes from PostgreSQL's: same string literals, E'' strings, dollar
        // quoting, quoted identifiers and nested comments, so the PostgreSQL dialect of the
        // lexer finds statement boundaries and ? placeholders the way DuckDB will. ? becomes
        // $1, $2, ... which DuckDB binds positionally; ?? is a literal ?.
        var prepared = _preparer.Prepare(sql ?? string.Empty, SqlDialect.PostgreSql);

        // Not a security boundary (dynamic SQL can spell it differently; CloseConnection is the
        // real guard), just a clear answer to the plain form of the one call known to break an
        // instance under the lock.
        if (prepared.Text.Contains("enable_logging", StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalMcpException(ErrorCode.Usage, "enable_logging is not available in the workspace.");
        }

        if (prepared.ParameterCount != parameters.Count)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                string.Create(CultureInfo.InvariantCulture, $"The statement has {prepared.ParameterCount} placeholder(s) but {parameters.Count} parameter(s) were given."));
        }

        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i] is not (null or string or long or double or decimal or bool))
            {
                throw new LocalMcpException(
                    ErrorCode.Usage,
                    string.Create(CultureInfo.InvariantCulture, $"Parameter {i + 1} has an unsupported type; use null, a string, a number or a boolean."));
            }
        }

        return prepared;
    }

    private static (IReadOnlyList<ColumnInfo> Columns, List<JsonObject> Rows, bool Truncated) ReadRows(DuckDBDataReader reader, QueryLimits limits)
    {
        var fieldCount = reader.FieldCount;
        var rawNames = new string[fieldCount];
        var types = new DuckDB.NET.Native.DuckDBType[fieldCount];
        for (var i = 0; i < fieldCount; i++)
        {
            rawNames[i] = reader.GetName(i);
            types[i] = DuckDbValues.ParseType(reader.GetDataTypeName(i));
        }

        DataTable? schema = null;
        if (types.Contains(DuckDB.NET.Native.DuckDBType.Decimal))
        {
            schema = reader.GetSchemaTable();
        }

        var names = ColumnNames.MakeUnique(rawNames);
        var columns = new ColumnInfo[fieldCount];
        for (var i = 0; i < fieldCount; i++)
        {
            columns[i] = new ColumnInfo(names[i], DuckDbValues.TypeName(types[i], schema?.Rows[i]));
        }

        var size = ResultJson.SizeOf(new QueryResult(columns, [], int.MaxValue, false, long.MaxValue));
        var rows = new List<JsonObject>();
        var truncated = false;
        while (reader.Read())
        {
            if (rows.Count >= limits.MaxRows)
            {
                truncated = true;
                break;
            }

            var row = new JsonObject();
            for (var i = 0; i < fieldCount; i++)
            {
                row[names[i]] = reader.IsDBNull(i) ? null : DuckDbValues.Read(reader, i, types[i]);
            }

            var rowSize = ResultJson.SizeOf(row) + (rows.Count > 0 ? 1 : 0);
            if (size + rowSize > limits.MaxBytes)
            {
                truncated = true;
                break;
            }

            size += rowSize;
            rows.Add(row);
        }

        return (columns, rows, truncated);
    }

    private static void CheckReplace(DuckDBConnection connection, string table, bool replace)
    {
        if (!replace && Existing(connection, "main", table) is { } existing)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"The workspace already has a {existing.Kind.ToLowerInvariant()} named '{existing.Name}'. Pass replace to overwrite it or choose another name.");
        }
    }

    /// <summary>Pairs of absolute path and agent-facing text for <see cref="RunAsync{T}"/>.</summary>
    private static (string Path, string Display)[] Redactions(params string[] pairs)
    {
        var result = new (string, string)[pairs.Length / 2];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = (pairs[2 * i], pairs[(2 * i) + 1]);
        }

        return result;
    }

    /// <summary>
    /// Replaces absolute paths in a DuckDB message with what the agent may see (SPEC 5: errors
    /// never contain absolute paths): the given paths, the workspace's own directory, and the
    /// user profile (DuckDB names its extension directory under it, for example when
    /// <c>duckdb_extensions()</c> is refused).
    /// </summary>
    private string Redact(string message, IReadOnlyList<(string Path, string Display)>? redactions)
    {
        var pairs = (redactions ?? [])
            .Concat([(Directory, "<workspace>"), (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<user profile>")])
            .OrderByDescending(p => p.Item1.Length);
        foreach (var (path, display) in pairs)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            message = message
                .Replace(path, display, StringComparison.OrdinalIgnoreCase)
                .Replace(path.Replace('\\', '/'), display, StringComparison.OrdinalIgnoreCase);
        }

        return message;
    }

    private static void RequireTableName(string table)
    {
        if (!WorkspaceNames.IsValidTable(table))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{table}' is not a valid workspace table name: use 1-{WorkspaceNames.MaxLength} letters, digits and underscores, starting with a letter or underscore.");
        }
    }

    /// <summary>The path as the agent names it, <c>&lt;folder&gt;/&lt;relative path&gt;</c>, when it lies under the folder.</summary>
    internal static string AgentPath(ResolvedPath file, string target)
    {
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(file.Folder.Path), target);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                return file.Folder.Name + "/" + relative.Replace('\\', '/');
            }
        }
        catch (ArgumentException)
        {
        }

        return file.Folder.Name + "/" + Path.GetFileName(target);
    }

    private static void TryExecute(DuckDBConnection connection, string sql)
    {
        try
        {
            DuckDbSql.Execute(connection, sql);
        }
        catch (DuckDBException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;

    /// <summary>What a body running under <see cref="RunAsync{T}"/> gets: the combined token and the size-limit switch.</summary>
    private sealed record OperationContext(CancellationTokenSource SizeExceeded, CancellationToken Token);
}
