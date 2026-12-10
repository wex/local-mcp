using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Data;

/// <summary>The query pipeline of SPEC 5, 6 and 7.2 (WP 1B).</summary>
internal sealed class QueryRunner : IQueryRunner
{
    /// <summary>The longest delay a <see cref="CancellationTokenSource"/> timer accepts.</summary>
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly IProfileStore _profiles;
    private readonly ISecretStore _secrets;
    private readonly Dictionary<DatabaseKind, IDatabaseDriver> _drivers;
    private readonly ISqlPreparer _preparer;
    private readonly IPauseState _pause;
    private readonly TimeProvider _time;

    public QueryRunner(
        IProfileStore profiles,
        ISecretStore secrets,
        IEnumerable<IDatabaseDriver> drivers,
        ISqlPreparer preparer,
        IPauseState pause,
        TimeProvider time)
    {
        _profiles = profiles;
        _secrets = secrets;
        _preparer = preparer;
        _pause = pause;
        _time = time;

        var byKind = new Dictionary<DatabaseKind, IDatabaseDriver>();
        foreach (var driver in drivers)
        {
            byKind.TryAdd(driver.Kind, driver);
        }

        _drivers = byKind;
    }

    public async Task<QueryResult> QueryAsync(StatementRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = _time.GetTimestamp();
        var profile = await ResolveProfileAsync(request.Profile, cancellationToken).ConfigureAwait(false);
        var driver = ResolveDriver(profile.Kind);
        var prepared = Prepare(driver, request);
        var limits = profile.QueryCeiling.LowerTo(request.Limits);
        var secrets = await _secrets.GetAllAsync(profile.Id, cancellationToken).ConfigureAwait(false);

        var (columns, rows, truncated) = await RunAsync(
            driver,
            profile,
            secrets,
            AccessMode.ReadOnly,
            limits.Timeout,
            linkPause: true,
            async (connection, token) =>
            {
                var transaction = await driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, token).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var command = CreateCommand(driver, connection, transaction, prepared, request.Parameters, limits.Timeout);
                    await using (command.ConfigureAwait(false))
                    {
                        RowSet result;
                        var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false))
                        {
                            result = await ReadRowsAsync(driver, reader, limits, token).ConfigureAwait(false);
                        }

                        // Read-only work is never committed (SPEC 7.2).
                        await transaction.RollbackAsync(token).ConfigureAwait(false);
                        return result;
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);

        return new QueryResult(columns, rows, rows.Count, truncated, ElapsedMs(started));
    }

    public async Task<T> StreamAsync<T>(StreamRequest request, Func<StreamContext, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(consume);
        var profile = await ResolveProfileAsync(request.Profile, cancellationToken).ConfigureAwait(false);
        var driver = ResolveDriver(profile.Kind);
        var statement = new StatementRequest(request.Profile, request.Sql, request.Parameters);
        var prepared = Prepare(driver, statement);
        var timeout = profile.LoadCeiling.LowerTo(new RequestedLoadLimits(Timeout: request.Timeout)).Timeout;
        var secrets = await _secrets.GetAllAsync(profile.Id, cancellationToken).ConfigureAwait(false);

        return await RunAsync(
            driver,
            profile,
            secrets,
            AccessMode.ReadOnly,
            timeout,
            linkPause: true,
            async (connection, token) =>
            {
                var transaction = await driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, token).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var command = CreateCommand(driver, connection, transaction, prepared, request.Parameters, timeout);
                    await using (command.ConfigureAwait(false))
                    {
                        T result;
                        var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false))
                        {
                            result = await consume(new StreamContext(profile, driver, reader), token).ConfigureAwait(false);
                        }

                        // Read-only work is never committed (SPEC 7.2).
                        await transaction.RollbackAsync(token).ConfigureAwait(false);
                        return result;
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExecResult> ExecAsync(StatementRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = _time.GetTimestamp();
        var profile = await ResolveProfileAsync(request.Profile, cancellationToken).ConfigureAwait(false);
        if (profile.WriteMode == WriteMode.Never)
        {
            throw new LocalMcpException(
                ErrorCode.WriteNotAllowed,
                $"Profile '{profile.Name}' does not allow writes. Only the user can change its write mode in the app.");
        }

        var driver = ResolveDriver(profile.Kind);
        var prepared = Prepare(driver, request);
        var limits = profile.QueryCeiling.LowerTo(request.Limits);
        var secrets = await _secrets.GetAllAsync(profile.Id, cancellationToken).ConfigureAwait(false);

        var affected = await RunAsync(
            driver,
            profile,
            secrets,
            AccessMode.ReadWrite,
            limits.Timeout,
            linkPause: true,
            async (connection, token) =>
            {
                var transaction = await driver.BeginTransactionAsync(connection, AccessMode.ReadWrite, token).ConfigureAwait(false);
                await using (transaction.ConfigureAwait(false))
                {
                    var command = CreateCommand(driver, connection, transaction, prepared, request.Parameters, limits.Timeout);
                    await using (command.ConfigureAwait(false))
                    {
                        var rows = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        await transaction.CommitAsync(token).ConfigureAwait(false);
                        return rows;
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);

        return new ExecResult(Math.Max(affected, 0), ElapsedMs(started));
    }

    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(string profile, string? schema, CancellationToken cancellationToken)
    {
        var resolved = await ResolveProfileAsync(profile, cancellationToken).ConfigureAwait(false);
        var driver = ResolveDriver(resolved.Kind);
        var secrets = await _secrets.GetAllAsync(resolved.Id, cancellationToken).ConfigureAwait(false);
        return await RunAsync(
            driver,
            resolved,
            secrets,
            AccessMode.ReadOnly,
            resolved.QueryCeiling.Timeout,
            linkPause: true,
            (connection, token) => driver.ListTablesAsync(connection, NullIfEmpty(schema), token),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken)
    {
        var resolved = await ResolveProfileAsync(profile, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(table))
        {
            throw new LocalMcpException(ErrorCode.Usage, "A table name is required.");
        }

        var driver = ResolveDriver(resolved.Kind);
        var secrets = await _secrets.GetAllAsync(resolved.Id, cancellationToken).ConfigureAwait(false);
        var description = await RunAsync(
            driver,
            resolved,
            secrets,
            AccessMode.ReadOnly,
            resolved.QueryCeiling.Timeout,
            linkPause: true,
            (connection, token) => driver.DescribeTableAsync(connection, table, token),
            cancellationToken).ConfigureAwait(false);

        return description
            ?? throw new LocalMcpException(ErrorCode.Usage, $"Table '{table}' does not exist. Use db_tables to list the tables.");
    }

    public async Task<SchemaResult> SchemaAsync(string profile, string? schema, RequestedLimits? limits, CancellationToken cancellationToken)
    {
        var resolved = await ResolveProfileAsync(profile, cancellationToken).ConfigureAwait(false);
        var driver = ResolveDriver(resolved.Kind);
        var effective = resolved.QueryCeiling.LowerTo(limits);
        var secrets = await _secrets.GetAllAsync(resolved.Id, cancellationToken).ConfigureAwait(false);

        var descriptions = await RunAsync(
            driver,
            resolved,
            secrets,
            AccessMode.ReadOnly,
            effective.Timeout,
            linkPause: true,
            async (connection, token) =>
            {
                var tables = await driver.ListTablesAsync(connection, NullIfEmpty(schema), token).ConfigureAwait(false);
                var result = new List<TableDescription>(tables.Count);
                foreach (var table in tables)
                {
                    var name = table.Schema is null
                        ? QuoteForDescribe(table.Name, driver.Dialect)
                        : QuoteForDescribe(table.Schema, driver.Dialect) + "." + QuoteForDescribe(table.Name, driver.Dialect);
                    var description = await driver.DescribeTableAsync(connection, name, token).ConfigureAwait(false);
                    if (description is not null)
                    {
                        result.Add(description);
                    }
                }

                return result;
            },
            cancellationToken).ConfigureAwait(false);

        return FitSchema(descriptions, effective.MaxBytes);
    }

    public Task TestConnectionAsync(Profile profile, string? secret, CancellationToken cancellationToken) =>
        TestConnectionAsync(profile, new ProfileSecrets(secret), cancellationToken);

    public async Task TestConnectionAsync(Profile profile, ProfileSecrets secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var driver = ResolveDriver(profile.Kind);
        await RunAsync(
            driver,
            profile,
            secrets ?? ProfileSecrets.None,
            AccessMode.ReadOnly,
            profile.QueryCeiling.Timeout,
            linkPause: false,
            async (connection, _) =>
            {
                await connection.CloseAsync().ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps the longest prefix of <paramref name="tables"/> whose result, including the list of
    /// omitted names, fits in <paramref name="maxBytes"/> (SPEC 5: whole tables are left out).
    /// </summary>
    internal static SchemaResult FitSchema(IReadOnlyList<TableDescription> tables, long maxBytes)
    {
        var names = tables.Select(t => t.Schema is null ? t.Name : $"{t.Schema}.{t.Name}").ToList();

        // Envelope with "false" (one byte longer than "true") so the estimate is an upper bound.
        var envelope = ResultJson.SizeOf(new SchemaResult([], false, []));
        var tableSizes = tables.Select(t => ResultJson.SizeOf(t)).ToList();
        var nameSizes = names.Select(n => ResultJson.SizeOf(n)).ToList();

        // size(k) = envelope + k tables + (n - k) omitted names, each list with commas between items.
        var n = tables.Count;
        var tablesPrefix = new long[n + 1];
        var namesSuffix = new long[n + 1];
        for (var i = 0; i < n; i++)
        {
            tablesPrefix[i + 1] = tablesPrefix[i] + tableSizes[i];
        }

        for (var i = n - 1; i >= 0; i--)
        {
            namesSuffix[i] = namesSuffix[i + 1] + nameSizes[i];
        }

        var keep = 0;
        for (var k = n; k >= 0; k--)
        {
            var size = envelope
                + tablesPrefix[k] + Math.Max(k - 1, 0)
                + namesSuffix[k] + Math.Max(n - k - 1, 0);
            if (size <= maxBytes)
            {
                keep = k;
                break;
            }
        }

        return new SchemaResult(tables.Take(keep).ToList(), keep < n, names.Skip(keep).ToList());
    }

    private static async Task<RowSet> ReadRowsAsync(IDatabaseDriver driver, DbDataReader reader, QueryLimits limits, CancellationToken token)
    {
        var fieldCount = reader.FieldCount;
        var rawNames = new string[fieldCount];
        for (var i = 0; i < fieldCount; i++)
        {
            rawNames[i] = reader.GetName(i);
        }

        var names = ColumnNames.MakeUnique(rawNames);
        var columns = new ColumnInfo[fieldCount];
        for (var i = 0; i < fieldCount; i++)
        {
            columns[i] = new ColumnInfo(names[i], driver.GetColumnTypeName(reader, i));
        }

        // Upper bound of everything but the rows: the largest row count and elapsed time,
        // and "false" for truncated.
        var size = ResultJson.SizeOf(new QueryResult(columns, [], int.MaxValue, false, long.MaxValue));
        var rows = new List<JsonObject>();
        var truncated = false;

        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (rows.Count >= limits.MaxRows)
            {
                truncated = true;
                break;
            }

            var row = new JsonObject();
            for (var i = 0; i < fieldCount; i++)
            {
                row[names[i]] = await reader.IsDBNullAsync(i, token).ConfigureAwait(false) ? null : ReadValue(driver, reader, i);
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

        return new RowSet(columns, rows, truncated);
    }

    private static JsonNode? ReadValue(IDatabaseDriver driver, DbDataReader reader, int ordinal) =>
        driver.TryReadValue(reader, ordinal, out var value) ? value : ValueMapper.Map(reader.GetValue(ordinal));

    private static DbCommand CreateCommand(
        IDatabaseDriver driver,
        DbConnection connection,
        DbTransaction transaction,
        PreparedSql prepared,
        IReadOnlyList<object?> parameters,
        TimeSpan timeout)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Running the caller's SQL is the purpose of this pipeline; values are bound as parameters.
        command.CommandText = prepared.Text;
#pragma warning restore CA2100

        // The pipeline's token enforces the timeout; the driver's own timeout is only a backstop.
        command.CommandTimeout = (int)Math.Min(int.MaxValue - 1, Math.Ceiling(timeout.TotalSeconds)) + 1;
        driver.BindParameters(command, parameters);
        return command;
    }

    /// <summary>
    /// Opens a connection and runs <paramref name="body"/> under the timeout, the caller's token
    /// and (for agent calls) the pause token, and maps failures to <see cref="LocalMcpException"/>.
    /// </summary>
    private async Task<T> RunAsync<T>(
        IDatabaseDriver driver,
        Profile profile,
        ProfileSecrets secrets,
        AccessMode mode,
        TimeSpan timeout,
        bool linkPause,
        Func<DbConnection, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        var pauseToken = linkPause ? _pause.RunningToken : CancellationToken.None;
        using var timeoutSource = timeout < MaxTimerDelay
            ? new CancellationTokenSource(timeout, _time)
            : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token, pauseToken);

        T result;
        try
        {
            var connection = await driver.OpenAsync(profile, secrets, mode, linked.Token).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                result = await body(connection, linked.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (linked.IsCancellationRequested && ex is not LocalMcpException)
        {
            // Engines report a cancelled statement in their own ways (an OperationCanceledException,
            // an "interrupted" error, ...); what matters is which token caused it.
            throw Stopped(ex);
        }
        catch (LocalMcpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var translated = driver.TranslateException(ex);
            if (translated is not null)
            {
                throw translated;
            }

            if (ex is DbException db)
            {
                throw new LocalMcpException(ErrorCode.QueryError, db.Message, ex);
            }

            throw;
        }

        // Some statements end normally when the server interrupts them (MySQL's SLEEP() and
        // BENCHMARK() return a value): a result that arrives after the timeout, a pause or a
        // cancellation is not the statement's real result, so it is never returned.
        if (linked.IsCancellationRequested)
        {
            throw Stopped(null);
        }

        return result;

        Exception Stopped(Exception? inner)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new OperationCanceledException("The call was cancelled.", inner, cancellationToken);
            }

            if (pauseToken.IsCancellationRequested)
            {
                return new LocalMcpException(ErrorCode.Paused, "The user paused the server; the statement was cancelled.", inner);
            }

            return new LocalMcpException(
                ErrorCode.Timeout,
                string.Create(CultureInfo.InvariantCulture, $"The statement did not finish within {timeout.TotalSeconds:0.###} s."),
                inner);
        }
    }

    private async Task<Profile> ResolveProfileAsync(string? name, CancellationToken cancellationToken)
    {
        var profile = string.IsNullOrWhiteSpace(name)
            ? null
            : await _profiles.FindAsync(name, cancellationToken).ConfigureAwait(false);

        if (profile is null || !profile.EnabledForAgents)
        {
            throw new LocalMcpException(
                ErrorCode.UnknownProfile,
                $"Unknown profile '{name}'. Call list_profiles to see the available profiles.");
        }

        return profile;
    }

    private IDatabaseDriver ResolveDriver(DatabaseKind kind) =>
        _drivers.TryGetValue(kind, out var driver)
            ? driver
            : throw new LocalMcpException(ErrorCode.ConnectionFailed, $"No driver for {kind} is installed in this build.");

    private PreparedSql Prepare(IDatabaseDriver driver, StatementRequest request)
    {
        var parameters = request.Parameters ?? [];
        var prepared = _preparer.Prepare(request.Sql, driver.Dialect);
        if (prepared.ParameterCount != parameters.Count)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The statement has {prepared.ParameterCount} placeholder(s) but {parameters.Count} parameter(s) were given."));
        }

        for (var i = 0; i < parameters.Count; i++)
        {
            if (parameters[i] is not (null or string or long or double or decimal or bool))
            {
                throw new LocalMcpException(
                    ErrorCode.Usage,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Parameter {i + 1} has an unsupported type; use null, a string, a number or a boolean."));
            }
        }

        return prepared;
    }

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>Quotes an identifier for <see cref="IDatabaseDriver.DescribeTableAsync"/> in the dialect's syntax.</summary>
    private static string QuoteForDescribe(string identifier, SqlDialect dialect) => dialect == SqlDialect.MySql
        ? "`" + identifier.Replace("`", "``", StringComparison.Ordinal) + "`"
        : "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private sealed record RowSet(IReadOnlyList<ColumnInfo> Columns, IReadOnlyList<JsonObject> Rows, bool Truncated);
}
