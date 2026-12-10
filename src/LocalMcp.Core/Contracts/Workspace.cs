namespace LocalMcp.Core.Contracts;

/// <summary>File formats the workspace imports and exports (SPEC 9.2).</summary>
public enum FileFormat
{
    Csv,
    Parquet,
}

/// <summary>A table in the workspace. Column types are DuckDB type names, upper case.</summary>
public sealed record WorkspaceTableInfo(string Name, IReadOnlyList<ColumnInfo> Columns, long RowCount);

/// <summary>A column of a table the loader creates. <paramref name="DuckDbType"/> is a DuckDB type, e.g. <c>DECIMAL(18,4)</c>.</summary>
public sealed record WorkspaceColumn(string Name, string DuckDbType);

/// <summary>App-wide workspace settings; the user's values come from <see cref="IWorkspaceSettings"/> (the Workspace page).</summary>
public sealed record WorkspaceOptions
{
    /// <summary>Cap on one session's workspace file. Reaching it fails with <see cref="ErrorCode.LimitExceeded"/>.</summary>
    public long MaxBytesPerWorkspace { get; init; } = 10L * 1024 * 1024 * 1024;

    /// <summary>Limits for <c>workspace_query</c> results, which go to the model's context like <c>db_query</c>'s.</summary>
    public QueryLimits QueryLimits { get; init; } = QueryLimits.Default;

    /// <summary>Timeout for one import or export.</summary>
    public TimeSpan FileTimeout { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>
    /// DuckDB <c>memory_limit</c> of one workspace. DuckDB's own default is 80% of RAM per
    /// instance, which several sessions could exceed together; above the limit DuckDB spills to
    /// the workspace's temp directory.
    /// </summary>
    public long MemoryLimitBytes { get; init; } = 1L * 1024 * 1024 * 1024;

    /// <summary>DuckDB <c>threads</c> of one workspace.</summary>
    public int Threads { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
}

/// <summary>
/// The user's workspace settings, edited in the app and stored under
/// <c>AppPaths.SettingsDirectory</c>. A new workspace takes <see cref="Current"/> when it is
/// created; open workspaces keep the settings they started with.
/// </summary>
public interface IWorkspaceSettings
{
    WorkspaceOptions Current { get; }

    /// <summary>Validates and stores; invalid values fail with <see cref="ErrorCode.Usage"/>.</summary>
    Task SaveAsync(WorkspaceOptions options, CancellationToken cancellationToken = default);

    event EventHandler? Changed;
}

/// <summary>Workspace table names: <c>[A-Za-z_][A-Za-z0-9_]{0,62}</c>, case-insensitive.</summary>
public static class WorkspaceNames
{
    public const int MaxLength = 63;

    public static bool IsValidTable(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// One workspace per MCP session (WP 2A). Also an <see cref="ISessionObserver"/>: the
/// workspace of a session is closed and its file deleted when the session ends.
/// </summary>
public interface IWorkspaceManager
{
    /// <summary>The session's workspace, created on first use under <c>AppPaths.WorkspacesDirectory</c>.</summary>
    Task<IWorkspace> GetAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Closes and deletes the session's workspace, if it has one. Never throws.</summary>
    ValueTask CloseAsync(string sessionId);

    /// <summary>Deletes workspace files left by a crash (no live session owns them). Called once at start-up.</summary>
    Task CleanUpOrphansAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A session's DuckDB workspace (SPEC 9.2). Agent SQL runs with external access disabled
/// and the configuration locked: it cannot read or write files, load extensions or reach the
/// network. File access happens only through <see cref="ImportAsync"/> and
/// <see cref="ExportAsync"/>, with paths already checked by <see cref="ISharedFolders"/>.
/// Safe for concurrent calls from one session (calls may be serialised).
/// </summary>
public interface IWorkspace
{
    string SessionId { get; }

    /// <summary>Current size of the workspace file in bytes.</summary>
    long SizeBytes { get; }

    Task<IReadOnlyList<WorkspaceTableInfo>> ListTablesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Runs one DuckDB statement. It may create, change or drop workspace tables; the
    /// workspace is the agent's scratch space. Results follow
    /// <see cref="WorkspaceOptions.QueryLimits"/> lowered by <paramref name="limits"/>, and the
    /// SPEC 6 shape and type mapping. Placeholders are <c>?</c> as in <c>db_query</c>.
    /// </summary>
    Task<QueryResult> QueryAsync(string sql, IReadOnlyList<object?> parameters, RequestedLimits? limits, CancellationToken cancellationToken);

    /// <summary>
    /// Starts a new table that rows are streamed into (used by <see cref="IWorkspaceLoader"/>).
    /// An existing table with that name fails with <see cref="ErrorCode.Usage"/> unless
    /// <paramref name="replace"/>; the old table is replaced only when the writer completes.
    /// </summary>
    Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, CancellationToken cancellationToken);

    /// <summary>Loads a CSV or Parquet file into a new table (same <paramref name="replace"/> rule).</summary>
    Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the result of one DuckDB query to a file. The path was resolved for writing,
    /// including the overwrite decision; the workspace writes to a temporary file next to it
    /// and moves it into place.
    /// </summary>
    Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, CancellationToken cancellationToken);
}

/// <summary>
/// Appends rows to a table that <see cref="IWorkspace.CreateTableAsync"/> started. Disposing
/// without <see cref="CompleteAsync"/> drops the new table. Not thread-safe.
/// </summary>
public interface IWorkspaceTableWriter : IAsyncDisposable
{
    long RowCount { get; }

    /// <summary>
    /// Appends one row, values in column order. Values are null or one of: bool, sbyte,
    /// short, int, long, byte, ushort, uint, ulong, System.Numerics.BigInteger, float, double,
    /// decimal, string, byte[], Guid, DateTime, DateTimeOffset, DateOnly, TimeOnly, TimeSpan.
    /// Throws <see cref="LocalMcpException"/> with <see cref="ErrorCode.LimitExceeded"/> when
    /// the workspace reaches <see cref="WorkspaceOptions.MaxBytesPerWorkspace"/>.
    /// </summary>
    void AppendRow(ReadOnlySpan<object?> values);

    Task<WorkspaceTableInfo> CompleteAsync(CancellationToken cancellationToken);
}

/// <summary>Limits a <c>workspace_load</c> call asks for; see <see cref="LoadLimits.LowerTo"/>.</summary>
public sealed record RequestedLoadLimits(long? MaxRows = null, long? MaxBytes = null, TimeSpan? Timeout = null);

/// <summary>A <c>workspace_load</c> call.</summary>
/// <param name="Profile">Source profile.</param>
/// <param name="Sql">One read-only statement with <c>?</c> placeholders.</param>
/// <param name="Parameters">Values for the placeholders.</param>
/// <param name="Table">Workspace table to create (<see cref="WorkspaceNames"/>).</param>
/// <param name="Replace">Replace an existing table of that name.</param>
/// <param name="Limits">Lowers the profile's <see cref="Profile.LoadCeiling"/>.</param>
public sealed record LoadRequest(
    string Profile,
    string Sql,
    IReadOnlyList<object?> Parameters,
    string Table,
    bool Replace = false,
    RequestedLoadLimits? Limits = null);

/// <summary>
/// Result of a load. When <see cref="LoadLimits.MaxRows"/> or <see cref="LoadLimits.MaxBytes"/>
/// is reached the rows loaded so far are kept and <see cref="Truncated"/> is true; reaching
/// the workspace size cap fails with <see cref="ErrorCode.LimitExceeded"/> instead.
/// </summary>
public sealed record LoadResult(WorkspaceTableInfo Table, bool Truncated, long ElapsedMs);

/// <summary>Result of an export.</summary>
/// <param name="Path">The agent-facing path, <c>&lt;folder name&gt;/&lt;relative path&gt;</c>; never an absolute path.</param>
public sealed record ExportResult(string Path, FileFormat Format, long RowCount, long Bytes, long ElapsedMs);

/// <summary>
/// Streams a read-only query from a profile into a workspace table (WP 2C), mapping source
/// types to DuckDB types without losing precision (SPEC 9.2). The rows never pass through
/// the model.
/// </summary>
public interface IWorkspaceLoader
{
    Task<LoadResult> LoadAsync(IWorkspace workspace, LoadRequest request, CancellationToken cancellationToken);
}
