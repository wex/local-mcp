using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Contracts;

/// <summary>File formats the workspace imports and exports (SPEC 9.2).</summary>
public enum FileFormat
{
    Csv,
    Parquet,

    /// <summary>
    /// Excel workbook (<c>.xlsx</c>): import reads one sheet, cached values, nothing evaluated
    /// (WP 8D); export writes one sheet, text never as a formula (PLAN 7i).
    /// </summary>
    Xlsx,

    /// <summary>JSON: an array of objects or one object on import; an array of row objects on export.</summary>
    Json,

    /// <summary>Newline-delimited JSON: one object per line.</summary>
    Ndjson,
}

/// <summary>Options of <see cref="IWorkspace.ImportAsync(string, ResolvedPath, FileFormat, bool, ImportOptions, CancellationToken)"/>.</summary>
public sealed record ImportOptions
{
    public static readonly ImportOptions Default = new();

    /// <summary>For <see cref="FileFormat.Xlsx"/>: the sheet to read by name (case-insensitive); null reads the first sheet. Other formats refuse it.</summary>
    public string? Sheet { get; init; }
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

    /// <summary>
    /// Cap on all saved workspaces together (<see cref="ISavedWorkspaces"/>). A
    /// <c>workspace_save</c> that would go above it fails with <see cref="ErrorCode.LimitExceeded"/>.
    /// </summary>
    public long MaxBytesSavedWorkspaces { get; init; } = 20L * 1024 * 1024 * 1024;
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
/// Saved workspace names: 1-64 characters from <c>[A-Za-z0-9._-]</c>, starting with a letter or
/// digit, not ending with a dot, case-insensitive. Names that Windows reserves for devices
/// (<c>CON</c>, <c>NUL</c>, <c>COM1</c>, ... also before a dot) are refused. The file is
/// <c>&lt;name&gt;.duckdb</c>.
/// </summary>
public static class SavedWorkspaceNames
{
    public const int MaxLength = 64;

    /// <summary>Extension of saved workspace files and of DuckDB files in shared folders.</summary>
    public const string FileExtension = ".duckdb";

    private static readonly string[] DeviceNames =
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength || !char.IsAsciiLetterOrDigit(name[0]) || name[^1] == '.')
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }
        }

        var stem = name.Split('.')[0];
        return !DeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Why <paramref name="name"/> is not valid, for a <see cref="ErrorCode.Usage"/> message.</summary>
    public static string Rule => CoreText.Message("SavedWorkspace.NameRule", MaxLength);
}

/// <summary>
/// A profile that rows of a workspace table came from: its <see cref="Profile.Id"/>, which stays
/// when the profile is renamed, and its name when the rows were loaded.
/// </summary>
public sealed record SourceProfile(Guid Id, string Name, SourceKind Kind = SourceKind.Profile);

/// <summary>What a <see cref="SourceProfile"/> names: a database profile or an API source (PLAN 7g).</summary>
public enum SourceKind
{
    Profile,
    Api,
}

/// <summary>
/// Where the rows of one table came from (SPEC 9.2). <paramref name="Profiles"/> are the profiles
/// its rows may have come from through the workspace. <paramref name="UnknownOrigin"/> is true
/// when some rows may have come from anywhere else: a file (<c>workspace_import</c>, a DuckDB file
/// from a shared folder, a project package), a table an agent created with SQL, or a saved
/// workspace that has no record of its sources.
/// </summary>
/// <param name="Table">The table, <c>schema.table</c> outside <c>main</c>.</param>
public sealed record TableSource(string Table, IReadOnlyList<SourceProfile> Profiles, bool UnknownOrigin)
{
    /// <summary>A table of unknown origin.</summary>
    public static TableSource Unknown(string table) => new(table, [], true);
}

/// <summary>A saved workspace as listed for the user and agents.</summary>
/// <param name="Name">The name, in the case it was saved with.</param>
/// <param name="SizeBytes">Size of the file.</param>
/// <param name="Tables">Its tables (<c>schema.table</c> outside <c>main</c>), empty when <paramref name="Problem"/> is set.</param>
/// <param name="Modified">When it was last saved.</param>
/// <param name="Problem">Why the file could not be read, or null.</param>
public sealed record SavedWorkspaceInfo(string Name, long SizeBytes, IReadOnlyList<string> Tables, DateTimeOffset Modified, string? Problem = null)
{
    /// <summary>
    /// Where each table's rows came from, recorded when the workspace was saved (a sidecar file
    /// next to it). A table without an entry is of unknown origin.
    /// </summary>
    public IReadOnlyList<TableSource> Sources { get; init; } = [];

    /// <summary>The recorded source of <paramref name="table"/>; unknown origin when none was recorded.</summary>
    public TableSource SourceOf(string table) =>
        Sources.FirstOrDefault(s => string.Equals(s.Table, table, StringComparison.OrdinalIgnoreCase)) ?? TableSource.Unknown(table);

    /// <summary>Every profile a table's rows came from, once each (by id).</summary>
    public IReadOnlyList<SourceProfile> SourceProfiles =>
        Tables.SelectMany(t => SourceOf(t).Profiles).DistinctBy(p => p.Id).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>True when the file could not be read or a table has rows of unknown origin.</summary>
    public bool HasUnknownOrigin => Problem is not null || Tables.Any(t => SourceOf(t).UnknownOrigin);
}

/// <summary>
/// Where <c>workspace_save</c> writes or <c>workspace_open</c> reads: a saved workspace by
/// name, or a DuckDB file in a shared folder that <see cref="ISharedFolders"/> resolved.
/// Exactly one of <see cref="Name"/> and <see cref="File"/> is set.
/// </summary>
public sealed record SavedWorkspaceLocation
{
    private SavedWorkspaceLocation(string? name, ResolvedPath? file)
    {
        Name = name;
        File = file;
    }

    public string? Name { get; }

    public ResolvedPath? File { get; }

    /// <summary>A saved workspace; the name is checked by the store (<see cref="SavedWorkspaceNames"/>).</summary>
    public static SavedWorkspaceLocation Saved(string name) => new(name ?? throw new ArgumentNullException(nameof(name)), null);

    /// <summary>
    /// A file in a shared folder, resolved for <see cref="FileIntent.Write"/> (save, with the
    /// overwrite decision) or <see cref="FileIntent.Read"/> (open).
    /// </summary>
    public static SavedWorkspaceLocation InFile(ResolvedPath file) => new(null, file ?? throw new ArgumentNullException(nameof(file)));
}

/// <summary>Result of a save: the tables written, the file's size and the time taken.</summary>
public sealed record WorkspaceSaveResult(IReadOnlyList<WorkspaceTableInfo> Tables, long Bytes, long ElapsedMs);

/// <summary>Result of an open: the tables created in the session's workspace.</summary>
public sealed record WorkspaceOpenResult(IReadOnlyList<WorkspaceTableInfo> Tables, long ElapsedMs);

/// <summary>
/// The saved, named workspaces (WP 4C): DuckDB files under the app's data directory that
/// outlive sessions and restarts, within their own total size cap
/// (<see cref="WorkspaceOptions.MaxBytesSavedWorkspaces"/>). Agents save and open them through
/// <see cref="IWorkspaceManager"/>; deleting and renaming is for the user only (the Workspace
/// page) and is not exposed as an MCP tool.
/// </summary>
public interface ISavedWorkspaces
{
    /// <summary>The folder holding the saved workspaces, shown to the user.</summary>
    string Directory { get; }

    /// <summary>The saved workspaces by name. A file that cannot be read is listed with a <see cref="SavedWorkspaceInfo.Problem"/>.</summary>
    Task<IReadOnlyList<SavedWorkspaceInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes a saved workspace; an unknown name fails with <see cref="ErrorCode.Usage"/>.</summary>
    Task DeleteAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames a saved workspace. Fails with <see cref="ErrorCode.Usage"/> for an unknown or
    /// invalid name or when <paramref name="newName"/> is taken (a change of case only is allowed).
    /// </summary>
    Task RenameAsync(string name, string newName, CancellationToken cancellationToken = default);

    /// <summary>Raised after a save, delete or rename.</summary>
    event EventHandler? Changed;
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

    /// <summary>
    /// Deletes workspace files left by a crash (no live session owns them), and temporary files
    /// of saves that did not finish. Saved workspaces are never removed. Called once at start-up.
    /// </summary>
    Task CleanUpOrphansAsync(CancellationToken cancellationToken);

    /// <summary>The saved workspaces (list, and the user's delete and rename).</summary>
    ISavedWorkspaces Saved { get; }

    /// <summary>
    /// Writes the tables of the session's workspace (columns and rows; not views, macros,
    /// constraints or indexes) to a new DuckDB file: a saved workspace, replacing one of that
    /// name only when <paramref name="overwrite"/>, within
    /// <see cref="WorkspaceOptions.MaxBytesSavedWorkspaces"/>; or a file in a shared folder,
    /// replacing it only when the <see cref="ResolvedPath"/> says so. Fails with
    /// <see cref="ErrorCode.Usage"/> when the workspace has no tables.
    /// </summary>
    Task<WorkspaceSaveResult> SaveAsync(string sessionId, SavedWorkspaceLocation target, bool overwrite, CancellationToken cancellationToken);

    /// <summary>
    /// Copies the tables of a saved workspace or of a DuckDB file in a shared folder into the
    /// session's workspace. The source is untrusted: it is read only in file mode, read-only,
    /// with nothing else allowed, and only its tables' rows are copied (views, macros and settings
    /// in it are ignored). A table name that exists in the workspace fails with
    /// <see cref="ErrorCode.Usage"/> unless <paramref name="replace"/>; nothing is changed then.
    /// The workspace size cap applies. A file written by a newer DuckDB fails with
    /// <see cref="ErrorCode.Usage"/>.
    /// </summary>
    Task<WorkspaceOpenResult> OpenAsync(string sessionId, SavedWorkspaceLocation source, bool replace, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="SaveAsync(string, SavedWorkspaceLocation, bool, CancellationToken)"/> for a
    /// caller that may replace only some saved workspaces (a remote client, SPEC 7.4): when the
    /// target is an existing saved workspace, <paramref name="mayReplace"/> decides, under the
    /// name's lock in the real store, whether it may be replaced; when it may not, the call fails
    /// with <see cref="ErrorCode.NotAllowedForClient"/> and nothing changes. Null allows all.
    /// </summary>
    /// <remarks>The default checks the listing first, without the lock; the real manager checks under it.</remarks>
    async Task<WorkspaceSaveResult> SaveAsync(string sessionId, SavedWorkspaceLocation target, bool overwrite, Func<SavedWorkspaceInfo, bool>? mayReplace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (mayReplace is not null && overwrite && target.Name is { } name)
        {
            var existing = (await Saved.ListAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null && !mayReplace(existing))
            {
                throw SavedWorkspaceRefusals.MayNotReplace(existing.Name);
            }
        }

        return await SaveAsync(sessionId, target, overwrite, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="OpenAsync(string, SavedWorkspaceLocation, bool, CancellationToken)"/> for a
    /// caller that may open only some saved workspaces (a remote client, SPEC 7.4):
    /// <paramref name="mayOpen"/> decides, under the name's lock in the real store, from the
    /// saved workspace's recorded sources; one it may not open fails exactly as a missing one.
    /// Null allows all. Files in shared folders are not affected.
    /// </summary>
    /// <remarks>The default checks the listing first, without the lock; the real manager checks under it.</remarks>
    async Task<WorkspaceOpenResult> OpenAsync(string sessionId, SavedWorkspaceLocation source, bool replace, Func<SavedWorkspaceInfo, bool>? mayOpen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (mayOpen is not null && source.Name is { } name)
        {
            var existing = (await Saved.ListAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing is null || !mayOpen(existing))
            {
                throw SavedWorkspaceRefusals.NotFound(name);
            }
        }

        return await OpenAsync(sessionId, source, replace, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The errors a saved workspace that a caller may not use gives (<see cref="IWorkspaceManager"/>).</summary>
public static class SavedWorkspaceRefusals
{
    /// <summary>The same error a missing saved workspace gives, so a hidden one is not revealed.</summary>
    public static LocalMcpException NotFound(string name) =>
        new(ErrorCode.Usage, $"There is no saved workspace named '{name}'. list_saved_workspaces shows the saved workspaces.");

    /// <summary>A remote client tried to replace a saved workspace it may not open.</summary>
    public static LocalMcpException MayNotReplace(string name) =>
        new(ErrorCode.NotAllowedForClient, $"This client is connected remotely and may not replace the saved workspace '{name}'. Choose another name.");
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

    /// <summary>
    /// <see cref="CreateTableAsync(string, IReadOnlyList{WorkspaceColumn}, bool, CancellationToken)"/>
    /// for rows loaded from <paramref name="source"/>: the workspace records it as the table's
    /// source (<see cref="TableSource"/>), and <c>workspace_save</c> keeps it with the saved
    /// workspace. A table created without a source is of unknown origin.
    /// </summary>
    Task<IWorkspaceTableWriter> CreateTableAsync(string table, IReadOnlyList<WorkspaceColumn> columns, bool replace, SourceProfile source, CancellationToken cancellationToken) =>
        CreateTableAsync(table, columns, replace, cancellationToken);

    /// <summary>Loads a file into a new table (same <paramref name="replace"/> rule). The file is untrusted.</summary>
    Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ImportAsync(string, ResolvedPath, FileFormat, bool, CancellationToken)"/> with
    /// <paramref name="options"/> (an Excel sheet). The default accepts only
    /// <see cref="ImportOptions.Default"/>-equivalent options; the workspace overrides it.
    /// </summary>
    Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, ImportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Sheet is null
            ? ImportAsync(table, file, format, replace, cancellationToken)
            : throw new LocalMcpException(ErrorCode.Usage, "This workspace cannot read a sheet by name.");
    }

    /// <summary>
    /// Writes the result of one DuckDB query to a file. The path was resolved for writing,
    /// including the overwrite decision; the workspace writes to a temporary file next to it
    /// and moves it into place.
    /// </summary>
    Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ExportAsync(string, IReadOnlyList{object?}, ResolvedPath, FileFormat, CancellationToken)"/>
    /// with <paramref name="options"/> (an Excel sheet name, PLAN 7i). The default accepts only
    /// options without a sheet; the workspace overrides it.
    /// </summary>
    Task<ExportResult> ExportAsync(string sql, IReadOnlyList<object?> parameters, ResolvedPath file, FileFormat format, ExportOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Sheet is null
            ? ExportAsync(sql, parameters, file, format, cancellationToken)
            : throw new LocalMcpException(ErrorCode.Usage, "This workspace cannot name a sheet.");
    }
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
public sealed record ExportResult(string Path, FileFormat Format, long RowCount, long Bytes, long ElapsedMs)
{
    /// <summary>For <see cref="FileFormat.Xlsx"/>: the sheet written (PLAN 7i); null for other formats.</summary>
    public string? Sheet { get; init; }

    /// <summary>For <see cref="FileFormat.Xlsx"/>: cells cut at Excel's 32,767 characters.</summary>
    public long? CellsCut { get; init; }

    /// <summary>For <see cref="FileFormat.Xlsx"/>: cells that had characters XML does not allow removed.</summary>
    public long? CellsCleaned { get; init; }
}

/// <summary>Options of an export (PLAN 7i).</summary>
public sealed record ExportOptions
{
    public static readonly ExportOptions Default = new();

    /// <summary>For <see cref="FileFormat.Xlsx"/>: the sheet's name (Excel's rules); null writes <c>Sheet1</c>. Other formats refuse it.</summary>
    public string? Sheet { get; init; }
}

/// <summary>
/// Streams a read-only query from a profile into a workspace table (WP 2C), mapping source
/// types to DuckDB types without losing precision (SPEC 9.2). The rows never pass through
/// the model.
/// </summary>
public interface IWorkspaceLoader
{
    Task<LoadResult> LoadAsync(IWorkspace workspace, LoadRequest request, CancellationToken cancellationToken);
}
