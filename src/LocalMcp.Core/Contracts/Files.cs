namespace LocalMcp.Core.Contracts;

public enum FolderAccess
{
    ReadOnly,
    ReadWrite,
}

/// <summary>A folder the user has shared with agents (SPEC 8.3).</summary>
public sealed record SharedFolder
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Name agents use in paths: <c>&lt;name&gt;/&lt;relative path&gt;</c>. [A-Za-z0-9._-],
    /// 1-64 characters, at least one letter or digit, unique case-insensitively.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Absolute path of the folder. In a portable copy a folder inside the project's files
    /// folder is stored relative to the project instead (<c>files\data</c>, PLAN 7j) and
    /// resolved at every use, so it survives a move.
    /// </summary>
    public required string Path { get; init; }

    public FolderAccess Access { get; init; } = FolderAccess.ReadOnly;
}

public enum FileIntent
{
    Read,
    Write,
}

/// <summary>A path that <see cref="ISharedFolders.ResolveAsync"/> has checked, with links resolved.</summary>
/// <param name="FullPath">The final path (links and 8.3 names resolved).</param>
/// <param name="Folder">The shared folder it is in.</param>
/// <param name="Overwrite">
/// True only when the file existed at resolve time and the caller asked to overwrite it. A
/// writer must not replace a file that appears later unless this is true.
/// </param>
public sealed record ResolvedPath(string FullPath, SharedFolder Folder, bool Overwrite = false);

public enum SharedEntryKind
{
    File,
    Folder,
}

/// <summary>An entry of a shared folder listing. <paramref name="Size"/> is null for folders.</summary>
public sealed record SharedEntry(string Name, SharedEntryKind Kind, long? Size, DateTimeOffset Modified);

/// <summary>A listing of one folder inside a shared folder; <see cref="Path"/> is the agent-facing path.</summary>
public sealed record SharedListing(string Path, IReadOnlyList<SharedEntry> Entries, bool Truncated);

/// <summary>
/// The user's shared folders and the only way agent-supplied paths become file paths
/// (WP 2B). Stored under <c>AppPaths.SettingsDirectory</c>.
/// </summary>
public interface ISharedFolders
{
    Task<IReadOnlyList<SharedFolder>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or updates by Id. Fails with <see cref="ErrorCode.Usage"/> for an invalid or
    /// duplicate name, a folder that is neither absolute nor (in a portable copy) inside the project's files folder, a missing folder, a folder whose final target is a drive
    /// or share root, a system or profile folder or local-mcp's own folders, and a read-only
    /// folder inside a read-write one.
    /// </summary>
    Task SaveAsync(SharedFolder folder, CancellationToken cancellationToken = default);

    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);

    event EventHandler? Changed;

    /// <summary>
    /// Turns a path from an agent into a checked file path.
    /// <list type="bullet">
    /// <item><paramref name="path"/> is <c>&lt;folder name&gt;/&lt;relative path&gt;</c> (either
    /// slash). Absolute paths, drive letters, UNC paths, <c>..</c> that leaves the folder and
    /// alternate data streams fail.</item>
    /// <item>Symbolic links and junctions are resolved; the final target must still be inside
    /// the shared folder.</item>
    /// <item><see cref="FileIntent.Read"/>: the file must exist. <see cref="FileIntent.Write"/>:
    /// the folder must be <see cref="FolderAccess.ReadWrite"/>, the parent directory must
    /// exist, and an existing file fails unless <paramref name="overwrite"/>.</item>
    /// </list>
    /// Files with more than one hard link are refused. Every failure, including an unreadable
    /// settings file, is <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/>; the
    /// message never reveals anything about paths outside the shared folders.
    /// </summary>
    Task<ResolvedPath> ResolveAsync(string path, FileIntent intent, bool overwrite, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists one folder: <paramref name="path"/> is <c>&lt;folder name&gt;</c> or
    /// <c>&lt;folder name&gt;/&lt;relative folder&gt;</c>, with the same textual and link rules as
    /// <see cref="ResolveAsync"/>. Not recursive. Folders come first, then files, each by name.
    /// Entries an agent could not use are left out without a trace: links leading outside the
    /// shared folder or nowhere, files with several hard links, hidden and system entries, and
    /// names that are not valid path segments. At most <paramref name="maxEntries"/> entries;
    /// <see cref="SharedListing.Truncated"/> says whether more exist. Failures are
    /// <see cref="ErrorCode.Usage"/>, as for <see cref="ResolveAsync"/>.
    /// </summary>
    Task<SharedListing> ListFilesAsync(string path, int maxEntries, CancellationToken cancellationToken = default);
}
