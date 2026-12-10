using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Files;

/// <summary>
/// <see cref="ISharedFolders"/> on a JSON file, <c>shared-folders.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> (SPEC 8.3, WP 2B).
/// </summary>
/// <remarks>
/// <para><b>Storage.</b> The file is read on first use and kept in memory; every change
/// rewrites it atomically (temporary file, then rename). All access to the list is serialised
/// by one lock. A file that cannot be read, does not parse, comes from a newer schema version
/// or holds an invalid entry is never overwritten: list, save and remove fail with
/// <see cref="ErrorCode.Internal"/> and a message naming the file and the problem, and
/// <see cref="ResolveAsync"/> fails with <see cref="ErrorCode.Usage"/> without naming the file.
/// Reading is retried on the next call.</para>
/// <para><b>What may be shared.</b> An existing, fully qualified folder that is not a drive or
/// share root, not inside or containing the Windows folder or local-mcp's own settings and
/// data folders, and not the user profile, AppData, Program Files or ProgramData folders or a
/// folder containing them. The check runs on the final target, so a link to C:\ is refused
/// like C:\ itself. Two shared folders may nest, except that a read-only folder may not be
/// the same as or inside a read-write one: agents could write there through the outer folder,
/// and the read-only marking would mislead the user.</para>
/// <para><b>Resolving agent paths.</b> See <see cref="AgentPathParser"/> for the textual rules
/// and <see cref="SharedPathResolver"/> for how links are followed and containment is checked.</para>
/// <para><b>Time of check and time of use.</b> The returned path is checked when
/// <see cref="ResolveAsync"/> runs; the caller opens it afterwards. A process running as the
/// same user that swaps a folder for a link in between can still redirect that open. Agents
/// cannot create links through MCP, so this needs another program (or an agent with a shell,
/// which SPEC 7.1 already treats as able to read the user's files). Callers narrow the gap by
/// opening the returned final path at once and, for writes, by writing to a temporary file
/// next to it and moving that into place.</para>
/// </remarks>
internal sealed class JsonSharedFolders : ISharedFolders, IDisposable
{
    public const string FileName = "shared-folders.json";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SharedFolderRules _rules;
    private List<SharedFolder>? _folders;

    public JsonSharedFolders(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
        _rules = new SharedFolderRules(paths);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public async Task<IReadOnlyList<SharedFolder>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(SharedFolder folder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (folder.Id == Guid.Empty)
        {
            throw Usage("The shared folder has no id.");
        }

        if (!SharedFolderRules.IsValidName(folder.Name))
        {
            throw Usage($"'{folder.Name}' is not a valid name. {SharedFolderRules.NameRule}");
        }

        if (!Enum.IsDefined(folder.Access))
        {
            throw Usage("Choose read-only or read-write access.");
        }

        var path = NormalizeFolderPath(folder.Path);
        folder = folder with { Path = path };
        if (!FileSystemPaths.TryResolve(path, out var target) || !target.IsDirectory)
        {
            throw Usage($"The folder '{path}' does not exist.");
        }

        if (_rules.CheckLocation(target.FinalPath) is { } reason)
        {
            throw Usage(reason);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var others = current.Where(f => f.Id != folder.Id).ToList();
            if (others.Find(f => NamesEqual(f.Name, folder.Name)) is { } sameName)
            {
                throw Usage($"A shared folder named '{sameName.Name}' already exists.");
            }

            CheckOverlap(folder, target.FinalPath, others);

            var next = others.Append(folder).ToList();
            Sort(next);
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _folders = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!current.Exists(f => f.Id == id))
            {
                return;
            }

            var next = current.Where(f => f.Id != id).ToList();
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _folders = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The returned <see cref="ResolvedPath.FullPath"/> is the final path, with links resolved.
    /// See the class remarks for the time-of-check/time-of-use gap that remains.
    /// </remarks>
    public async Task<ResolvedPath> ResolveAsync(string path, FileIntent intent, bool overwrite, CancellationToken cancellationToken = default)
    {
        // Text first: a path refused here never reaches the file system.
        var parsed = AgentPathParser.Parse(path);
        if (!Enum.IsDefined(intent))
        {
            throw Usage("Unknown file intent.");
        }

        IReadOnlyList<SharedFolder> folders;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            folders = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Internal)
        {
            // The message names the settings file, which is outside the shared folders.
            throw Usage("The shared folder settings cannot be read right now. The user can check them in the app.");
        }
        finally
        {
            _gate.Release();
        }

        var folder = folders.FirstOrDefault(f => NamesEqual(f.Name, parsed.FolderName))
            ?? throw Usage($"There is no shared folder named '{parsed.FolderName}'. Call list_shared_folders to see the folders the user has shared.");

        if (intent == FileIntent.Write && folder.Access != FolderAccess.ReadWrite)
        {
            throw Usage($"The shared folder '{folder.Name}' is read-only. Files can only be written to read-write shared folders.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return SharedPathResolver.Resolve(parsed, folder, intent, overwrite, _rules);
    }

    public async Task<SharedListing> ListFilesAsync(string path, int maxEntries, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);
        var parsed = AgentPathParser.Parse(path, directory: true);
        var folder = await FindFolderAsync(parsed.FolderName, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return SharedPathResolver.List(parsed, folder, _rules, maxEntries);
    }

    public void Dispose() => _gate.Dispose();

    private async Task<SharedFolder> FindFolderAsync(string name, CancellationToken cancellationToken)
    {
        IReadOnlyList<SharedFolder> folders;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            folders = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Internal)
        {
            // The message names the settings file, which is outside the shared folders.
            throw Usage("The shared folder settings cannot be read right now. The user can check them in the app.");
        }
        finally
        {
            _gate.Release();
        }

        return folders.FirstOrDefault(f => NamesEqual(f.Name, name))
            ?? throw Usage($"There is no shared folder named '{name}'. Call list_shared_folders to see the folders the user has shared.");
    }

    /// <summary>A fully qualified, normal (not device or stream) path without a trailing separator.</summary>
    internal static string NormalizeFolderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw Usage("Choose a folder.");
        }

        path = path.Trim();
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)
            || path.StartsWith("//?/", StringComparison.Ordinal) || path.StartsWith("//./", StringComparison.Ordinal)
            || path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            throw Usage("Use a normal folder path, such as C:\\Data\\Exports, not a device path.");
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw Usage($"'{path}' is not an absolute folder path. Use a full path such as C:\\Data\\Exports.");
        }

        if (OperatingSystem.IsWindows() && path.IndexOf(':', 2) >= 0)
        {
            throw Usage($"'{path}' is not a valid folder path.");
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Usage($"'{path}' is not a valid folder path.");
        }

        return Path.TrimEndingDirectorySeparator(full);
    }

    private static void CheckOverlap(SharedFolder folder, string finalPath, List<SharedFolder> others)
    {
        var comparison = FileSystemPaths.PolicyComparison;
        foreach (var other in others)
        {
            var otherPath = FileSystemPaths.Canonicalize(other.Path);
            if (string.Equals(otherPath, finalPath, comparison))
            {
                throw Usage($"This folder is already shared as '{other.Name}'.");
            }

            if (folder.Access == FolderAccess.ReadOnly && other.Access == FolderAccess.ReadWrite
                && FileSystemPaths.IsSameOrInside(finalPath, otherPath, comparison))
            {
                throw Usage($"This folder is inside the read-write shared folder '{other.Name}', so agents could write here anyway. Make '{other.Name}' read-only, or share this folder read-write.");
            }

            if (folder.Access == FolderAccess.ReadWrite && other.Access == FolderAccess.ReadOnly
                && FileSystemPaths.IsSameOrInside(otherPath, finalPath, comparison))
            {
                throw Usage($"The read-only shared folder '{other.Name}' is inside this folder, so agents could write there through this one. Share this folder read-only, or remove '{other.Name}' first.");
            }
        }
    }

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Sort(List<SharedFolder> folders) =>
        folders.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

    /// <summary>Returns the in-memory list, reading the file the first time. Caller holds the lock.</summary>
    private async Task<List<SharedFolder>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_folders is not null)
        {
            return _folders;
        }

        if (!File.Exists(FilePath))
        {
            return _folders = [];
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(FilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable("it could not be opened", ex);
        }

        SharedFoldersFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize(bytes, SharedFoldersJsonContext.Default.SharedFoldersFileDto);
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" (line {line + 1})" : string.Empty;
            throw Unreadable($"it is not valid JSON{where}", null);
        }

        if (file is null)
        {
            throw Unreadable("it is empty", null);
        }

        if (file.SchemaVersion <= 0)
        {
            throw Unreadable("it has no schemaVersion", null);
        }

        if (file.SchemaVersion > SharedFoldersFileDto.CurrentSchemaVersion)
        {
            throw Unreadable($"it was written by a newer version of local-mcp (schema version {file.SchemaVersion}, this version reads {SharedFoldersFileDto.CurrentSchemaVersion})", null);
        }

        var folders = new List<SharedFolder>();
        var index = 0;
        foreach (var dto in file.Folders ?? [])
        {
            index++;
            if (dto is null)
            {
                throw Unreadable($"folder {index} is null", null);
            }

            var folder = dto.ToFolder(out var missing)
                ?? throw Unreadable($"folder {index} has no '{missing}'", null);

            // Existence and location are checked when a path is resolved, so an unplugged
            // drive makes one folder unavailable instead of the whole file unreadable.
            if (!SharedFolderRules.IsValidName(folder.Name))
            {
                throw Unreadable($"folder {index} has an invalid name", null);
            }

            if (!Enum.IsDefined(folder.Access))
            {
                throw Unreadable($"folder {index} has an unknown access value", null);
            }

            try
            {
                if (!string.Equals(NormalizeFolderPath(folder.Path), folder.Path, StringComparison.Ordinal))
                {
                    throw Unreadable($"folder {index} has a path that is not in normal form", null);
                }
            }
            catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
            {
                throw Unreadable($"folder {index} has an invalid path: {ex.Message}", null);
            }

            if (folders.Exists(f => f.Id == folder.Id))
            {
                throw Unreadable($"folder {index} has the same id as an earlier one", null);
            }

            if (folders.Exists(f => NamesEqual(f.Name, folder.Name)))
            {
                throw Unreadable($"folder {index} has the same name as an earlier one ('{folder.Name}')", null);
            }

            folders.Add(folder);
        }

        Sort(folders);
        return _folders = folders;
    }

    private async Task WriteAsync(List<SharedFolder> folders, CancellationToken cancellationToken)
    {
        var file = new SharedFoldersFileDto
        {
            SchemaVersion = SharedFoldersFileDto.CurrentSchemaVersion,
            Folders = folders.Select(SharedFolderDto.From).ToList()!,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, SharedFoldersJsonContext.Default.SharedFoldersFileDto);

        try
        {
            await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"The shared folders file '{FilePath}' could not be saved: {ex.Message}", ex);
        }
    }

    private LocalMcpException Unreadable(string reason, Exception? inner) => new(
        ErrorCode.Internal,
        $"The shared folders file '{FilePath}' cannot be used: {reason}. It has been left unchanged; fix or move it, then try again.",
        inner);

    private static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
}
