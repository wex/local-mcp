namespace LocalMcp.Core.Contracts;

/// <summary>
/// The project package format (WP 6B): a <c>.lmcp</c> file, a zip archive with
/// <c>manifest.json</c> and, as chosen on export, <c>workspace.duckdb</c> (a saved workspace's
/// tables), <c>scripts.json</c> (saved scripts without any approval state) and
/// <c>profiles.json</c> (profile templates without secrets).
/// </summary>
public static class ProjectPackageFormat
{
    public const string FileExtension = ".lmcp";

    /// <summary>The <c>format</c> value of every manifest.</summary>
    public const string FormatName = "local-mcp-package";

    /// <summary>The newest format version this app reads; a newer one is refused.</summary>
    public const int Version = 2;

    /// <summary>
    /// The version written for a package without Python scripts, so older apps still read
    /// it. A package with a Python script is written as <see cref="Version"/> (2): an app from
    /// before Wave 10 would otherwise import it as JavaScript.
    /// </summary>
    public const int VersionWithoutPython = 1;

    public const string ManifestEntry = "manifest.json";

    public const string WorkspaceEntry = "workspace.duckdb";

    public const string ScriptsEntry = "scripts.json";

    public const string ProfilesEntry = "profiles.json";

    /// <summary>API source templates (PLAN 7i); an app from before Wave 11 ignores this entry.</summary>
    public const string ApisEntry = "apis.json";

    /// <summary>Longest created-by label.</summary>
    public const int MaxLabelLength = 200;

    /// <summary>Longest note.</summary>
    public const int MaxNoteLength = 4000;
}

/// <summary>
/// Limits on a package being read (untrusted input). The defaults hold any package the app
/// writes within the default saved-workspace cap.
/// </summary>
public sealed record ProjectPackageLimits
{
    /// <summary>The package file.</summary>
    public long MaxPackageBytes { get; init; } = 20L * 1024 * 1024 * 1024;

    /// <summary>Entries in the archive, known or not.</summary>
    public int MaxEntries { get; init; } = 64;

    /// <summary>The unpacked size of <c>manifest.json</c>, <c>profiles.json</c> and <c>apis.json</c> each.</summary>
    public long MaxJsonBytes { get; init; } = 1024 * 1024;

    /// <summary>The unpacked size of <c>scripts.json</c>.</summary>
    public long MaxScriptsBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>The unpacked size of <c>workspace.duckdb</c>.</summary>
    public long MaxWorkspaceBytes { get; init; } = 20L * 1024 * 1024 * 1024;

    /// <summary>All entries unpacked together.</summary>
    public long MaxTotalBytes { get; init; } = 20L * 1024 * 1024 * 1024 + 64L * 1024 * 1024;

    /// <summary>
    /// The highest unpacked-to-packed ratio of an entry larger than
    /// <see cref="RatioCheckAboveBytes"/>. Real data in a DuckDB file packs a few times at most; a
    /// zip bomb packs about a thousand times.
    /// </summary>
    public int MaxCompressionRatio { get; init; } = 100;

    /// <summary>Smaller entries are bounded by their size caps alone (a nearly empty DuckDB file is mostly zeros).</summary>
    public long RatioCheckAboveBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Scripts, profiles and API templates in one package, each.</summary>
    public int MaxItems { get; init; } = 1000;
}

/// <summary>What to put in a package.</summary>
public sealed record PackageExportRequest
{
    /// <summary>The saved workspace whose tables go in, or null for none.</summary>
    public string? SavedWorkspace { get; init; }

    /// <summary>Names of saved scripts. Their pre-approval and enabled state never travel.</summary>
    public IReadOnlyList<string> Scripts { get; init; } = [];

    /// <summary>Names of profiles, written as templates: never a password, key password or other secret.</summary>
    public IReadOnlyList<string> Profiles { get; init; } = [];

    /// <summary>Whether the templates carry the user name of each profile.</summary>
    public bool IncludeUsernames { get; init; }

    /// <summary>Names of API sources, written as templates: never the secret, write mode or enabled state (PLAN 7i).</summary>
    public IReadOnlyList<string> Apis { get; init; } = [];

    /// <summary>Whether the API templates carry each source's default headers (on by default).</summary>
    public bool IncludeApiHeaders { get; init; } = true;

    /// <summary>Who made it, as the user wants it shown (free text, may be empty).</summary>
    public string CreatedBy { get; init; } = string.Empty;

    public string Note { get; init; } = string.Empty;
}

/// <summary>What an export wrote.</summary>
public sealed record PackageExportResult(string Path, long Bytes, int Tables, int Scripts, int Profiles);

/// <summary>
/// A profile without anything secret: what the recipient needs to set up the same connection
/// with their own credentials.
/// </summary>
/// <param name="Options">Connection options the app knows to be harmless (TLS mode, timeouts, search path; see the service).</param>
public sealed record ProfileTemplate(
    string Name,
    string Description,
    DatabaseKind Kind,
    string? Host,
    int? Port,
    string? Database,
    string? Username,
    IReadOnlyDictionary<string, string> Options);

/// <summary>
/// An API source as it travels (PLAN 7i): no id, secret, write mode or enabled state. The
/// authentication keeps its kind and non-secret fields.
/// </summary>
public sealed record ApiTemplate(
    string Name,
    string Description,
    ApiKind Kind,
    string BaseUrl,
    ApiAuth Auth,
    IReadOnlyList<string> AllowedPaths,
    IReadOnlyList<string> ReadPostPaths,
    IReadOnlyDictionary<string, string> DefaultHeaders,
    IReadOnlyList<string> AllowedRequestHeaders,
    string? OpenApiUrl,
    ApiLimits ResponseCeiling,
    LoadLimits LoadCeiling,
    int RequestsPerMinute);

/// <summary>An API template of a package; <paramref name="NameTaken"/> when an API source or a profile already has its name.</summary>
public sealed record PackageApiPreview(ApiTemplate Api, bool NameTaken);

/// <summary>A saved script as it travels: no id, approval or enabled state.</summary>
public sealed record ScriptTemplate(string Name, string Description, string Source, IReadOnlyList<ScriptParameter> Parameters)
{
    /// <summary>The script's language (PLAN 7h); packages written before Wave 10 hold JavaScript.</summary>
    public ScriptLanguage Language { get; init; } = ScriptLanguage.JavaScript;
}

/// <summary>A table of a package, as the preview shows it.</summary>
/// <param name="RowCount">Counted in the file itself.</param>
/// <param name="SourceProfiles">The profiles the sender's app recorded as the table's sources: names on the sender's machine, for information only.</param>
/// <param name="UnknownOrigin">The sender's app recorded rows of unknown origin, or did not record the table.</param>
public sealed record PackageTablePreview(string Name, long RowCount, IReadOnlyList<string> SourceProfiles, bool UnknownOrigin);

/// <summary>A script of a package; <paramref name="NameTaken"/> when a saved script already has its name.</summary>
public sealed record PackageScriptPreview(ScriptTemplate Script, bool NameTaken);

/// <summary>A profile template of a package; <paramref name="NameTaken"/> when a profile or an API source already has its name.</summary>
public sealed record PackageProfilePreview(ProfileTemplate Profile, bool NameTaken);

/// <summary>A package checked and read (<see cref="IProjectPackageService.OpenAsync"/>); nothing is imported yet.</summary>
public sealed record PackagePreview
{
    /// <summary>Identifies the opened package to <see cref="IProjectPackageService.ImportAsync"/> and <see cref="IProjectPackageService.Close"/>.</summary>
    public required Guid Id { get; init; }

    public required string FileName { get; init; }

    public required long Bytes { get; init; }

    public required string AppVersion { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public string CreatedBy { get; init; } = string.Empty;

    public string Note { get; init; } = string.Empty;

    /// <summary>The name of the saved workspace in the sender's app, or null when the package has no tables.</summary>
    public string? WorkspaceName { get; init; }

    /// <summary>A saved workspace of that name exists here.</summary>
    public bool WorkspaceNameTaken { get; init; }

    public IReadOnlyList<PackageTablePreview> Tables { get; init; } = [];

    public IReadOnlyList<PackageScriptPreview> Scripts { get; init; } = [];

    public IReadOnlyList<PackageProfilePreview> Profiles { get; init; } = [];

    public IReadOnlyList<PackageApiPreview> Apis { get; init; } = [];
}

/// <summary>
/// What to import from an opened package, with the name each item gets here. Names already in
/// use fail with <see cref="ErrorCode.Usage"/> before anything is imported: nothing is replaced.
/// </summary>
public sealed record PackageImportRequest
{
    /// <summary>The name of the new saved workspace for the package's tables, or null to leave them out.</summary>
    public string? WorkspaceName { get; init; }

    /// <summary>Scripts to import: the package's name to the new name.</summary>
    public IReadOnlyDictionary<string, string> Scripts { get; init; } = new Dictionary<string, string>();

    /// <summary>Profiles to import: the package's name to the new name.</summary>
    public IReadOnlyDictionary<string, string> Profiles { get; init; } = new Dictionary<string, string>();

    /// <summary>API sources to import: the package's name to the new name. They arrive disabled, write mode never, without a secret.</summary>
    public IReadOnlyDictionary<string, string> Apis { get; init; } = new Dictionary<string, string>();
}

/// <summary>What an import created.</summary>
public sealed record PackageImportResult(string? WorkspaceName, IReadOnlyList<string> Scripts, IReadOnlyList<string> Profiles)
{
    /// <summary>API sources created (PLAN 7i).</summary>
    public IReadOnlyList<string> Apis { get; init; } = [];
}

/// <summary>
/// Project packages (WP 6B): the user shares a saved workspace, saved scripts and profile
/// templates with another user as one <c>.lmcp</c> file. Used only by the app's Sharing page;
/// there is no agent tool.
/// </summary>
/// <remarks>
/// A package from someone else is untrusted: <see cref="OpenAsync"/> checks every entry against
/// <see cref="ProjectPackageLimits"/> and the manifest schema, extracts nothing but the known
/// entries into the app's own folder under names the app chooses, reads the DuckDB file only the
/// way <c>workspace_open</c> reads a file, and runs nothing. Imported tables become a new saved
/// workspace of unknown origin, imported scripts are disabled for agents until the user enables
/// them on the Scripts page, and imported profiles are disabled for agents, never write and have
/// no secret.
/// </remarks>
public interface IProjectPackageService
{
    /// <summary>
    /// Writes a package to <paramref name="path"/> (replacing a file the user chose to replace)
    /// through a temporary file next to it. Unknown names fail with <see cref="ErrorCode.Usage"/>.
    /// </summary>
    Task<PackageExportResult> ExportAsync(PackageExportRequest request, string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks and reads the package at <paramref name="path"/> for a preview. A package that breaks
    /// any rule fails with <see cref="ErrorCode.Usage"/> and a message for the user. Call
    /// <see cref="Close"/> when done.
    /// </summary>
    Task<PackagePreview> OpenAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Imports what <paramref name="request"/> names from an opened package.</summary>
    Task<PackageImportResult> ImportAsync(Guid packageId, PackageImportRequest request, CancellationToken cancellationToken = default);

    /// <summary>Forgets an opened package and deletes what was extracted from it. Never throws.</summary>
    void Close(Guid packageId);
}
