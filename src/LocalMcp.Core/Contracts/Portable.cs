namespace LocalMcp.Core.Contracts;

/// <summary>
/// Names in a portable copy's folder (PLAN 7j). The program is in <c>current\</c>; next to it,
/// <c>project\project.json</c> turns portable mode on and <c>project\</c> holds everything the
/// app would otherwise keep in <c>%AppData%</c> and <c>%LocalAppData%</c>.
/// </summary>
public static class PortableLayout
{
    /// <summary>The folder next to the program's folder that holds the project.</summary>
    public const string ProjectFolder = "project";

    /// <summary>Its existence in <see cref="ProjectFolder"/> turns portable mode on.</summary>
    public const string ProjectFile = "project.json";

    /// <summary>Held open while the app runs, so a second computer cannot open the same folder.</summary>
    public const string LockFile = "project.lock";

    /// <summary><c>AppPaths.SettingsDirectory</c> under <see cref="ProjectFolder"/>.</summary>
    public const string SettingsFolder = "settings";

    /// <summary>The project's own files: the only part of the project folder that can be shared with agents.</summary>
    public const string FilesFolder = "files";

    /// <summary>Parent of the folders bound to one Windows account on one computer (<c>AppPaths.MachineDirectory</c>).</summary>
    public const string MachineFolder = "machine";

    /// <summary>Written into <c>AppPaths.MachineDirectory</c> once the first-use dialog has been answered.</summary>
    public const string FirstUseFile = "first-use.json";

    /// <summary>Velopack's folder for the program itself.</summary>
    public const string ProgramFolder = "current";

    /// <summary>Velopack's stub next to <see cref="ProgramFolder"/>; it starts the program through <see cref="UpdaterExecutable"/>.</summary>
    public const string StubExecutable = "local-mcp.exe";

    /// <summary>Velopack's updater. The stub does not start without it, so a copy keeps it although a portable copy never updates.</summary>
    public const string UpdaterExecutable = "Update.exe";

    /// <summary>Velopack's empty marker file in a portable folder.</summary>
    public const string VelopackMarker = ".portable";

    /// <summary>The format of <see cref="ProjectFile"/> this version writes. A higher one is refused.</summary>
    public const int FormatVersion = 1;

    /// <summary>Longest project name.</summary>
    public const int MaxNameLength = 100;
}

/// <summary>The content of <c>project.json</c>.</summary>
public sealed record ProjectInfo
{
    public int Format { get; init; } = PortableLayout.FormatVersion;

    /// <summary>Random, made at the first start. Copies of one project share it.</summary>
    public required Guid Id { get; init; }

    /// <summary>Shown in the window title and the tray. The folder's name until the user changes it.</summary>
    public required string Name { get; init; }

    /// <summary>The app version that last opened the project, or null before the first start.</summary>
    public string? LastOpenedBy { get; init; }
}

/// <summary>
/// The project of a portable copy (PLAN 7j). In an installed copy <see cref="Current"/> is null
/// and the other members throw <see cref="InvalidOperationException"/>.
/// </summary>
public interface IProjectStore
{
    /// <summary>
    /// The project, or null in an installed copy. A <c>project.json</c> that is empty or lacks an
    /// id or a name (as in a freshly unpacked release zip) is completed and saved on first read.
    /// Throws <see cref="LocalMcpException"/> (<see cref="ErrorCode.Usage"/>) when the file cannot
    /// be read or has a newer format; the file is then left as it is.
    /// </summary>
    ProjectInfo? Current { get; }

    /// <summary>Raised after <see cref="Rename"/> or <see cref="MarkOpened"/> saved a change.</summary>
    event EventHandler? Changed;

    /// <summary>Changes the project's name (trimmed, 1 to <see cref="PortableLayout.MaxNameLength"/> characters, no control characters); otherwise <see cref="ErrorCode.Usage"/>.</summary>
    void Rename(string name);

    /// <summary>Records <paramref name="appVersion"/> as the version that last opened the project.</summary>
    void MarkOpened(string appVersion);
}

/// <summary>
/// What the first-use dialog shows (PLAN 7j, "First use on a computer"). Names are the
/// user's own names of profiles, APIs, scripts and folders.
/// </summary>
public sealed record FirstUseSummary
{
    public required string ProjectName { get; init; }

    public int Profiles { get; init; }

    public int Apis { get; init; }

    public int JavaScriptScripts { get; init; }

    public int PythonScripts { get; init; }

    public int SavedWorkspaces { get; init; }

    public int SharedFolders { get; init; }

    /// <summary>Profiles and APIs whose write mode is Allow.</summary>
    public IReadOnlyList<string> WritesWithoutAsking { get; init; } = [];

    /// <summary>Saved scripts marked to write or to run without asking.</summary>
    public IReadOnlyList<string> ScriptsWithoutAsking { get; init; } = [];

    /// <summary>Python is on in the project's settings.</summary>
    public bool PythonOn { get; init; }

    /// <summary>Shared folders with an absolute path: turned off whichever choice is made.</summary>
    public IReadOnlyList<string> AbsoluteFolders { get; init; } = [];

    /// <summary>SQLite profiles with an absolute database path: disabled whichever choice is made.</summary>
    public IReadOnlyList<string> AbsoluteSqliteProfiles { get; init; } = [];

    /// <summary>Profiles and APIs that use a password or key, which must be typed again on this computer.</summary>
    public int SecretsToEnter { get; init; }

    /// <summary>Whether anything in the project acts without asking.</summary>
    public bool ActsWithoutAsking => WritesWithoutAsking.Count > 0 || ScriptsWithoutAsking.Count > 0 || PythonOn;
}

/// <summary>
/// First use of a portable project by this Windows account on this computer (PLAN 7j). The app
/// asks before any listener starts, because it cannot tell the user's own folder on a second
/// computer from a folder someone else sent.
/// </summary>
public interface IFirstUse
{
    /// <summary>
    /// The summary to show, or null when nothing needs asking: an installed copy, a project this
    /// account has already answered for on this computer, or a project with nothing in it (which
    /// is then recorded as answered).
    /// </summary>
    Task<FirstUseSummary?> GetPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps the project's state, except that shared folders with absolute paths are removed and
    /// SQLite profiles with absolute paths are disabled. Records the answer.
    /// </summary>
    Task UseAsIsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Leaves the project as a <c>.lmcp</c> import would (SPEC 9.6): profiles and APIs disabled with
    /// write mode Never, scripts disabled and marked for review with their pre-approvals cleared,
    /// Python off, saved workspaces of unknown origin; and what <see cref="UseAsIsAsync"/> does to
    /// absolute paths. Records the answer.
    /// </summary>
    Task ReviewFirstAsync(CancellationToken cancellationToken = default);
}

/// <summary>The state a shared copy starts in, chosen by its sender.</summary>
public enum PortableStartState
{
    /// <summary>Written as a <c>.lmcp</c> import would leave it: everything waits for review.</summary>
    NeedsReview,

    /// <summary>Written as it is: enabled states, write modes, pre-approvals and Python settings are kept.</summary>
    ReadyToUse,
}

/// <summary>What goes into a portable copy (PLAN 7j, "Sharing a copy"). Items are named by their names.</summary>
public sealed record PortableCopyRequest
{
    /// <summary>The new project's name.</summary>
    public required string ProjectName { get; init; }

    public PortableStartState StartState { get; init; } = PortableStartState.NeedsReview;

    public IReadOnlyList<string> Profiles { get; init; } = [];

    /// <summary>Whether profiles keep their user names (as in <see cref="PackageExportRequest.IncludeUsernames"/>).</summary>
    public bool IncludeUsernames { get; init; }

    public IReadOnlyList<string> Apis { get; init; } = [];

    /// <summary>Whether APIs keep their default headers (as in <see cref="PackageExportRequest.IncludeApiHeaders"/>).</summary>
    public bool IncludeApiHeaders { get; init; } = true;

    public IReadOnlyList<string> Scripts { get; init; } = [];

    public IReadOnlyList<string> SavedWorkspaces { get; init; } = [];

    /// <summary>
    /// Shared folders whose content is copied to <c>project\files\&lt;name&gt;\</c> and shared there
    /// under the same name and access. A SQLite profile whose database is inside a copied folder
    /// gets the relative path. Folders not named here are left out.
    /// </summary>
    public IReadOnlyList<string> SharedFolders { get; init; } = [];

    /// <summary>uv and CPython.</summary>
    public bool IncludePythonRuntime { get; init; }

    /// <summary>The packages uv has downloaded. Only with <see cref="IncludePythonRuntime"/>.</summary>
    public bool IncludePythonPackages { get; init; }
}

/// <summary>Sizes before compression, for the dialog.</summary>
public sealed record PortableCopyEstimate(long ProgramBytes, long ProjectBytes, long FilesBytes, long PythonBytes)
{
    public long TotalBytes => ProgramBytes + ProjectBytes + FilesBytes + PythonBytes;
}

public sealed record PortableCopyResult(string Path, long Bytes)
{
    public int Profiles { get; init; }

    public int Apis { get; init; }

    public int Scripts { get; init; }

    public int SavedWorkspaces { get; init; }

    public int SharedFolders { get; init; }

    public bool PythonRuntime { get; init; }
}

/// <summary>
/// Writes a zip with the program and a new project (PLAN 7j). Never in a copy: secrets, tokens,
/// OAuth grants, tunnel and remote settings, client policies, the activity log, session
/// workspaces and the lock file. Links and junctions are never followed. Used by the Sharing
/// page only; there is no agent tool.
/// </summary>
public interface IPortableCopyExporter
{
    /// <summary>
    /// Null when a copy can be made; otherwise why not, for the user (for example a development
    /// build, which has no stub and no <c>Update.exe</c> next to its folder).
    /// </summary>
    string? UnavailableReason { get; }

    Task<PortableCopyEstimate> EstimateAsync(PortableCopyRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the copy to <paramref name="zipPath"/> through a temporary file next to it. Refuses
    /// (<see cref="ErrorCode.Usage"/>) an unknown name, a bad project name, a target inside a
    /// shared folder being copied, and an existing file unless <paramref name="overwrite"/>.
    /// <paramref name="progress"/> gets the uncompressed bytes written so far.
    /// </summary>
    Task<PortableCopyResult> ExportAsync(
        PortableCopyRequest request,
        string zipPath,
        bool overwrite,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default);
}
