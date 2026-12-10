using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>Saving the workspace's tables to a DuckDB file and copying a DuckDB file's tables in (WP 4C).</summary>
/// <remarks>
/// <para>Both run in file mode with exactly one DuckDB file allowed (and its WAL names, see
/// <see cref="DuckDbEngine.AllowedFor"/>), and run only SQL the app builds: <c>ATTACH</c>,
/// <c>CREATE SCHEMA</c>, <c>CREATE TABLE ... AS SELECT * FROM catalog.schema.table</c>,
/// <c>DETACH</c>. Catalog lookups call built-in functions by their <c>system.main</c> name, so
/// no macro an agent created runs; row counts and descriptions are read in agent mode.</para>
/// <para><b>Save: table by table, not a file copy.</b> Measured on DuckDB 1.5.6 with a 5-million
/// row table (4 columns) and a dropped 3-million row table: CHECKPOINT and copying the workspace
/// file took 35 ms but wrote 111 MB, because the file keeps the dropped table's blocks (DuckDB
/// never shrinks its file) and also carries views, macros and anything else the agent created;
/// copying the tables into a fresh file took 260 ms and wrote 59 MB (<c>COPY FROM DATABASE</c>:
/// 276 ms, 59 MB, but it copies views and macros too). Copying the tables back in took 265 ms.
/// The table copy is chosen: the file holds only tables and rows (what an open reads), its size
/// is what the data needs, and saving and opening share one code path. About 50 ms per million
/// rows is well inside the import/export timeout.</para>
/// <para><b>Generated columns.</b> DuckDB evaluates a generated (virtual) column whenever it is
/// read, and its expression may call functions such as <c>current_setting</c>. A table with
/// one is therefore never read in file mode: an open refuses the file, a save refuses the
/// table. DuckDB keeps no flag for them, only the <c>GENERATED ALWAYS AS</c> text in the CREATE
/// statement it renders itself, which is what is checked.</para>
/// </remarks>
internal sealed partial class DuckDbWorkspace
{
    /// <summary>How DuckDB renders a generated column in <c>duckdb_tables().sql</c>.</summary>
    private const string GeneratedMarker = " GENERATED ALWAYS AS";

    /// <summary>
    /// Writes every table of the workspace (not views, macros, constraints or indexes) to the new
    /// DuckDB file <paramref name="path"/>, which must not exist. The caller moves it into place
    /// and deletes it (and its WAL names) on failure.
    /// </summary>
    /// <param name="display">Names the target in messages.</param>
    /// <param name="maxBytes">The most the file may grow to, or null.</param>
    /// <param name="limitError">The error when <paramref name="maxBytes"/> is reached.</param>
    internal Task<SavedTables> SaveToFileAsync(
        string path,
        string display,
        long? maxBytes,
        Func<Exception?, LocalMcpException> limitError,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(limitError);

        return RunAsync(
            _options.FileTimeout,
            "the save",
            ctx =>
            {
                var agent = AgentConnection();
                var tables = BaseTables(agent, DuckDbSql.Catalog);
                if (tables.Count == 0)
                {
                    throw new LocalMcpException(
                        ErrorCode.Usage,
                        "The workspace has no tables to save. Create tables with workspace_load, workspace_import, workspace_open or CREATE TABLE in workspace_query first.");
                }

                foreach (var table in tables.Where(t => HasGeneratedColumn(t.Sql)))
                {
                    var name = TableDisplay(table.Schema, table.Name);
                    throw new LocalMcpException(
                        ErrorCode.Usage,
                        $"Table '{name}' has a generated column, which cannot be saved. Save a plain copy instead: CREATE TABLE {name}_copy AS SELECT * FROM {name}, then DROP TABLE {name}.");
                }

                var described = tables.Select(t => DescribeTable(agent, t.Schema, t.Name, ctx.Token)).ToList();
                var sources = tables.Select(t => OriginOf(t.Schema, t.Name).ToSource(TableDisplay(t.Schema, t.Name))).ToList();

                var alias = DuckDbSql.Identifier("local_mcp_target_" + Guid.NewGuid().ToString("N"));
                var connection = FileConnection(DuckDbEngine.AllowedFor(path));
                try
                {
                    DuckDbSql.Execute(connection, $"ATTACH {DuckDbSql.Literal(path)} AS {alias}");
                    foreach (var schema in OtherSchemas(tables))
                    {
                        DuckDbSql.Execute(connection, $"CREATE SCHEMA {alias}.{DuckDbSql.Identifier(schema)}");
                    }

                    var guard = new SizeGuard(maxBytes ?? long.MaxValue, 0);
                    using (maxBytes is null ? null : SizeMonitor.Start(this, () => FileSize(path), guard, ctx.SizeExceeded))
                    {
                        foreach (var table in tables)
                        {
                            ExecuteCancellable(
                                connection,
                                ctx,
                                $"CREATE TABLE {alias}.{DuckDbSql.Identifier(table.Schema)}.{DuckDbSql.Identifier(table.Name)} AS SELECT * FROM {DuckDbSql.Table(table.Schema, table.Name)}");
                        }

                        // DETACH checkpoints the new file, so it is complete without a WAL.
                        DuckDbSql.Execute(connection, $"DETACH {alias}");
                    }
                }
                finally
                {
                    CloseConnection();
                }

                if (maxBytes is { } cap && FileSize(path) > cap)
                {
                    throw limitError(null);
                }

                return new SavedTables(described, sources);
            },
            cancellationToken,
            Redactions(path, display),
            ex => limitError(ex));
    }

    /// <summary>
    /// Copies every table of the DuckDB file <paramref name="path"/> into the workspace, under
    /// the same schema and table names. The file is untrusted: it is attached read-only on a
    /// file-mode instance that allows only it, its views and macros are never used, and a file
    /// with generated columns is refused. Either all tables arrive or none (staging tables,
    /// renamed in one transaction). The workspace size cap applies.
    /// </summary>
    /// <param name="display">Names the source in messages.</param>
    /// <param name="originOf">Where each table's rows came from, by its name (<c>schema.table</c> outside <c>main</c>).</param>
    internal Task<IReadOnlyList<WorkspaceTableInfo>> OpenFromFileAsync(string path, string display, bool replace, Func<string, TableOrigin> originOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originOf);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var redactions = Redactions(path, display);
        LocalMcpException TooLarge(Exception? inner) => new(
            ErrorCode.LimitExceeded,
            $"Opening '{display}' would make the workspace larger than its size limit set in the app. Drop tables you no longer need (DROP TABLE name) and try again.",
            inner);

        return RunAsync(
            _options.FileTimeout,
            "opening the saved workspace",
            ctx =>
            {
                var agent = AgentConnection();
                var guard = CreateSizeGuard(agent);
                var alias = "local_mcp_source_" + Guid.NewGuid().ToString("N");
                var staged = new List<(string Schema, string Staging, string Table)>();
                var connection = FileConnection(DuckDbEngine.AllowedFor(path));
                try
                {
                    try
                    {
                        DuckDbSql.Execute(connection, $"ATTACH {DuckDbSql.Literal(path)} AS {DuckDbSql.Identifier(alias)} (READ_ONLY)");
                    }
                    catch (DuckDBException e)
                    {
                        throw new LocalMcpException(ErrorCode.Usage, $"'{display}' could not be opened as a DuckDB database: {Redact(e.Message, redactions)}", e);
                    }

                    var tables = BaseTables(connection, alias);
                    if (tables.Count == 0)
                    {
                        throw new LocalMcpException(ErrorCode.Usage, $"'{display}' has no tables.");
                    }

                    foreach (var table in tables.Where(t => HasGeneratedColumn(t.Sql)))
                    {
                        throw new LocalMcpException(
                            ErrorCode.Usage,
                            $"Table '{TableDisplay(table.Schema, table.Name)}' in '{display}' has a generated column. Files with generated columns are not opened, because the column's expression would run in the workspace.");
                    }

                    if (!replace)
                    {
                        var taken = tables
                            .Select(t => (t.Schema, Existing: Existing(connection, t.Schema, t.Name)))
                            .Where(t => t.Existing is not null)
                            .Select(t => $"{t.Existing!.Value.Kind.ToLowerInvariant()} '{TableDisplay(t.Schema, t.Existing.Value.Name)}'")
                            .ToList();
                        if (taken.Count > 0)
                        {
                            throw new LocalMcpException(
                                ErrorCode.Usage,
                                $"The workspace already has {string.Join(", ", taken)}. Pass replace true to replace them with the tables from '{display}', or drop them first.");
                        }
                    }

                    foreach (var schema in OtherSchemas(tables))
                    {
                        DuckDbSql.Execute(connection, $"CREATE SCHEMA IF NOT EXISTS {DuckDbSql.Catalog}.{DuckDbSql.Identifier(schema)}");
                    }

                    using (SizeMonitor.Start(this, guard, ctx.SizeExceeded))
                    {
                        foreach (var table in tables)
                        {
                            var staging = DuckDbSql.NewStagingName("open");
                            staged.Add((table.Schema, staging, table.Name));
                            ExecuteCancellable(
                                connection,
                                ctx,
                                $"CREATE TABLE {DuckDbSql.Table(table.Schema, staging)} AS SELECT * FROM {DuckDbSql.Identifier(alias)}.{DuckDbSql.Identifier(table.Schema)}.{DuckDbSql.Identifier(table.Name)}");
                        }
                    }

                    DuckDbSql.Execute(connection, $"DETACH {DuckDbSql.Identifier(alias)}");
                }
                catch
                {
                    foreach (var (schema, staging, _) in staged)
                    {
                        DropQuietly(connection, schema, staging);
                    }

                    CloseConnection();
                    throw;
                }

                // Back to agent mode before the tables are published and described.
                CloseConnection();
                agent = AgentConnection();
                try
                {
                    if (guard.Exceeded(SizeBytes))
                    {
                        throw TooLarge(null);
                    }

                    PublishAll(agent, staged, replace);
                    foreach (var (schema, _, table) in staged)
                    {
                        RecordOrigin(schema, table, originOf(TableDisplay(schema, table)));
                    }

                    return (IReadOnlyList<WorkspaceTableInfo>)staged
                        .Select(t => DescribeTable(agent, t.Schema, t.Table, ctx.Token))
                        .ToList();
                }
                catch
                {
                    foreach (var (schema, staging, _) in staged)
                    {
                        DropQuietly(agent, schema, staging);
                    }

                    throw;
                }
            },
            cancellationToken,
            redactions,
            TooLarge);
    }

    /// <summary>Size of a DuckDB file with its WAL.</summary>
    internal static long FileSize(string path) => FileLength(path) + FileLength(path + ".wal");

    private static bool HasGeneratedColumn(string? createSql) =>
        createSql is not null && createSql.Contains(GeneratedMarker, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> OtherSchemas(IEnumerable<(string Schema, string Name, string? Sql)> tables) =>
        tables.Select(t => t.Schema).Where(s => !string.Equals(s, "main", StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase);

    private static string TableDisplay(string schema, string name) =>
        string.Equals(schema, "main", StringComparison.Ordinal) ? name : schema + "." + name;
}

/// <summary>What a save wrote: the tables, and where each table's rows came from.</summary>
internal sealed record SavedTables(IReadOnlyList<WorkspaceTableInfo> Tables, IReadOnlyList<TableSource> Sources);
