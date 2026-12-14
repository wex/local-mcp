using DuckDB.NET.Data;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// Engine settings that are not user options: test hooks and tuning. The defaults are what the
/// app uses.
/// </summary>
internal sealed record WorkspaceEngineSettings
{
    public static WorkspaceEngineSettings Default { get; } = new();

    /// <summary>The app's settings: memory and threads from <see cref="WorkspaceOptions"/>.</summary>
    public static WorkspaceEngineSettings FromOptions(Contracts.WorkspaceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new WorkspaceEngineSettings
        {
            MemoryLimit = DuckDbSql.Memory(options.MemoryLimitBytes),
            Threads = options.Threads,
        };
    }

    /// <summary>DuckDB <c>memory_limit</c> per workspace, e.g. <c>32MB</c>. Null keeps DuckDB's default (80% of RAM).</summary>
    public string? MemoryLimit { get; init; }

    /// <summary>DuckDB <c>threads</c>. Null keeps DuckDB's default (one per core).</summary>
    public int? Threads { get; init; }

    /// <summary>How often a running statement checks the workspace size against the cap.</summary>
    public TimeSpan SizePollInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>A table writer checks the size every this many rows.</summary>
    public int SizeCheckRows { get; init; } = 2048;

    /// <summary>Caps on JSON, NDJSON and Excel files that are imported.</summary>
    public FileImportLimits FileLimits { get; init; } = FileImportLimits.Default;

    /// <summary>Excel's sheet limits for an export (rows, columns, characters in a cell).</summary>
    public Excel.XlsxExportLimits XlsxExport { get; init; } = Excel.XlsxExportLimits.Default;
}

/// <summary>
/// Opens a workspace file. This is where the security decision of SPEC 9.2 lives.
/// </summary>
/// <remarks>
/// <para><b>Verified with DuckDB 1.5.6 (DuckDB.NET 1.5.6.1).</b> With
/// <c>enable_external_access = false</c> every file and network access fails with a
/// permission error (<c>read_csv</c>, <c>read_text</c>, <c>glob</c>, <c>COPY TO</c>,
/// <c>ATTACH</c> of a file, <c>EXPORT</c>/<c>IMPORT DATABASE</c>, <c>INSTALL</c>,
/// <c>LOAD</c> of a non-built-in extension, http(s) URLs, persistent secrets), and with
/// <c>lock_configuration = true</c> no global setting can be changed any more (<c>SET</c>,
/// <c>RESET</c>, <c>PRAGMA</c> forms). DuckDB's <c>allowed_paths</c> and
/// <c>allowed_directories</c> do work together with both: the listed paths stay readable and
/// writable. But they can only be set <i>before</i> external access is disabled, and the
/// lock then freezes them for the life of the database instance.</para>
/// <para><b>Decision.</b> Shared folders change at run time and each folder has its own
/// read-only/read-write rule and overwrite check (SPEC 8.3), so listing them in
/// <c>allowed_directories</c> for the whole session would let agent SQL bypass those checks.
/// Instead a workspace is always opened in one of two modes, never both:</para>
/// <list type="bullet">
/// <item><b>Agent mode</b> (<see cref="OpenAgentMode"/>): no allowed paths. All agent SQL
/// runs only here.</item>
/// <item><b>File mode</b> (<see cref="OpenFileMode"/>): <c>allowed_paths</c> is exactly the
/// one path <see cref="Contracts.ISharedFolders"/> resolved for this call (plus the temporary
/// export file next to it), then external access off and the configuration locked. Only SQL
/// the app builds runs here: <c>CREATE TABLE ... AS SELECT * FROM read_csv('path')</c> and
/// <c>COPY staging_table TO 'path'</c>. An export first materialises the agent's query into a
/// staging table in agent mode, so not even the export's query runs with file access. Saved
/// workspaces (<c>workspace_save</c>, <c>workspace_open</c>) work the same way: <c>ATTACH</c> of
/// exactly one DuckDB file (read-only for an open), <c>CREATE TABLE ... AS SELECT * FROM</c> a
/// table named with its catalog, <c>DETACH</c>. DuckDB checks an attached file's WAL
/// (<c>file.wal</c>) and, when checkpointing, <c>file.wal.checkpoint</c> against
/// <c>allowed_paths</c> too, so those two names are allowed with the file
/// (<see cref="AllowedFor"/>).</item>
/// </list>
/// <para>Macros: agent SQL can create macros named like built-in functions
/// (<c>CREATE MACRO count(x)</c>, a table macro <c>read_csv</c> or <c>duckdb_tables</c>), and an
/// unqualified call then runs the macro on any instance opened on the workspace file, file mode
/// included, and also inside system views such as <c>information_schema.tables</c>. App SQL
/// therefore calls every function as <c>system.main.name</c> (<see cref="DuckDbSql.System"/>) and
/// uses no system views.</para>
/// <para>Switching modes closes the database instance and reopens the same file; calls of a
/// session are serialised, so agent SQL never runs while a file-mode instance is open. If the
/// instance could not be closed (a leaked connection), the setup statements fail on the locked
/// configuration and the call fails closed.</para>
/// <para>Extensions: autoinstall and autoload are off and community extensions disallowed;
/// built-in extensions (parquet, json) stay usable. Spilling to the session's own temp
/// directory keeps working with external access off, capped by
/// <c>max_temp_directory_size</c>.</para>
/// <para>Known DuckDB hole: <c>enable_logging(storage = 'file', ...)</c> is accepted under the
/// lock. The file access itself is refused, but every later statement on that instance fails,
/// and <i>closing</i> the instance then terminates the process (fail-fast in the native
/// destructor, seen as exit code 0xC0000409). The workspace therefore probes an instance before
/// closing it and keeps a broken one open for the rest of the process
/// (<see cref="CloseSafely"/>); the session's workspace is
/// unusable, the app survives, and the next start's orphan clean-up removes the files. The
/// plain spelling is also refused up front with <c>USAGE</c>.</para>
/// </remarks>
internal static class DuckDbEngine
{
    public static DuckDBConnection OpenAgentMode(string databasePath, string tempDirectory, long maxTempBytes, WorkspaceEngineSettings settings) =>
        Open(databasePath, tempDirectory, maxTempBytes, settings, []);

    public static DuckDBConnection OpenFileMode(string databasePath, string tempDirectory, long maxTempBytes, WorkspaceEngineSettings settings, IReadOnlyList<string> allowedPaths)
    {
        if (allowedPaths.Count == 0)
        {
            throw new ArgumentException("File mode needs at least one path.", nameof(allowedPaths));
        }

        return Open(databasePath, tempDirectory, maxTempBytes, settings, allowedPaths);
    }

    /// <summary>
    /// The paths file mode allows for one attached DuckDB file: the file, its WAL and the WAL's
    /// checkpoint file.
    /// </summary>
    public static IReadOnlyList<string> AllowedFor(string databaseFile) =>
        [databaseFile, databaseFile + ".wal", databaseFile + ".wal.checkpoint"];

    /// <summary>
    /// Closes a connection unless its instance is broken: an instance whose log storage points at
    /// a file it may not write fails every statement, and closing it terminates the process (see
    /// the remarks above). Such an instance is kept open for the rest of the process instead.
    /// </summary>
    public static void CloseSafely(DuckDBConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (IsHealthy(connection))
        {
            connection.Dispose();
        }
        else
        {
            Quarantine.Add(connection);
        }
    }

    /// <summary>The statements that lock an instance down, in the order DuckDB requires.</summary>
    internal static IReadOnlyList<string> SetupStatements(string tempDirectory, long maxTempBytes, WorkspaceEngineSettings settings, IReadOnlyList<string> allowedPaths)
    {
        var statements = new List<string>
        {
            // Directory settings must precede enable_external_access = false.
            "SET temp_directory = " + DuckDbSql.Literal(tempDirectory),
            "SET max_temp_directory_size = " + DuckDbSql.Literal(DuckDbSql.Memory(maxTempBytes)),
        };

        if (settings.MemoryLimit is { } memory)
        {
            statements.Add("SET memory_limit = " + DuckDbSql.Literal(memory));
        }

        if (settings.Threads is { } threads)
        {
            statements.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SET threads = {threads}"));
        }

        statements.Add("SET autoinstall_known_extensions = false");
        statements.Add("SET autoload_known_extensions = false");
        statements.Add("SET allow_community_extensions = false");
        if (allowedPaths.Count > 0)
        {
            statements.Add("SET allowed_paths = [" + string.Join(", ", allowedPaths.Select(DuckDbSql.Literal)) + "]");
        }

        statements.Add("SET enable_external_access = false");
        statements.Add("SET lock_configuration = true");
        return statements;
    }

    /// <summary>Connections that must never be closed (see <see cref="CloseSafely"/>). Kept reachable so no finalizer closes them.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentBag<DuckDBConnection> Quarantine = [];

    private static bool IsHealthy(DuckDBConnection connection)
    {
        try
        {
            return DuckDbSql.ScalarLong(connection, "SELECT 42") == 42;
        }
        catch (DuckDBException)
        {
            return false;
        }
    }

    private static DuckDBConnection Open(string databasePath, string tempDirectory, long maxTempBytes, WorkspaceEngineSettings settings, IReadOnlyList<string> allowedPaths)
    {
        Directory.CreateDirectory(tempDirectory);
        var builder = new DuckDBConnectionStringBuilder { DataSource = databasePath };
        var connection = new DuckDBConnection(builder.ConnectionString);
        try
        {
            connection.Open();
            foreach (var statement in SetupStatements(tempDirectory, maxTempBytes, settings, allowedPaths))
            {
                DuckDbSql.Execute(connection, statement);
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
