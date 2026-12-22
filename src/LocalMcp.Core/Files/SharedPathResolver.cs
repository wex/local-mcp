using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Files;

/// <summary>
/// The file-system half of <see cref="ISharedFolders.ResolveAsync"/>: takes a path that passed
/// <see cref="AgentPathParser"/> and finds what it really names.
/// </summary>
/// <remarks>
/// <para>The shared folder itself is resolved first (it may be reached through a link) and
/// re-checked against <see cref="SharedFolderRules.CheckLocation"/>, because a link can be
/// retargeted after the user added the folder. A folder stored relative to a portable
/// project (PLAN 7j) is first resolved against the project folder of the running copy, so it
/// follows the project when that moves. The path is then built on that final folder
/// and resolved by the file system as a whole: the deepest part of it that exists is opened,
/// every link on the way followed, and its final path must still be inside the final folder.
/// A part that exists but cannot be followed (a dangling link, a device) fails the same way as
/// a link that leads outside, so the answer never tells whether something outside exists.</para>
/// <para>Containment is compared case-sensitively on final paths, which the file system
/// returns in on-disk case, so a case-sensitive directory cannot make two different folders
/// look like one.</para>
/// </remarks>
internal static class SharedPathResolver
{
    public static ResolvedPath Resolve(AgentPath path, SharedFolder folder, FileIntent intent, bool overwrite, SharedFolderRules rules)
    {
        var display = folder.Name + "/" + string.Join('/', path.Segments);
        var root = ResolveRoot(folder, rules);

        // Callers read the folder's path as a full one (to name a file as the agent does, and
        // to keep it out of messages), so a project-relative folder gets the path it has now.
        if (ProjectPaths.IsProjectRelative(folder.Path))
        {
            folder = folder with { Path = root.FinalPath };
        }

        var segments = path.Segments;
        var n = segments.Count;
        var deepest = root;
        var existing = 0;
        for (var k = n; k >= 1; k--)
        {
            var candidate = Join(root.FinalPath, segments, k);
            if (FileSystemPaths.TryResolve(candidate, out var target))
            {
                deepest = target;
                existing = k;
                break;
            }

            if (FileSystemPaths.EntryExists(candidate))
            {
                throw LeadsOutside(display, folder.Name);
            }
        }

        if (!FileSystemPaths.IsSameOrInside(deepest.FinalPath, root.FinalPath, StringComparison.Ordinal))
        {
            throw LeadsOutside(display, folder.Name);
        }

        if (existing == n)
        {
            if (deepest.IsDirectory)
            {
                throw Usage($"'{display}' is a folder, not a file.");
            }

            if (deepest.LinkCount > 1)
            {
                throw Usage($"'{display}' has more than one hard link, so it may also be a file outside the shared folder. It cannot be used.");
            }

            if (intent == FileIntent.Write && !overwrite)
            {
                throw Usage($"'{display}' already exists. Ask to overwrite it, or choose another name.");
            }

            return new ResolvedPath(deepest.FinalPath, folder, Overwrite: intent == FileIntent.Write && overwrite);
        }

        if (intent == FileIntent.Read)
        {
            throw Usage($"'{display}' does not exist.");
        }

        if (existing < n - 1)
        {
            throw Usage($"The folder for '{display}' does not exist. Files can only be written into existing folders.");
        }

        if (!deepest.IsDirectory)
        {
            throw Usage($"'{display}' cannot be written: '{folder.Name}/{string.Join('/', segments.Take(n - 1))}' is a file, not a folder.");
        }

        return new ResolvedPath(Path.Join(deepest.FinalPath, segments[n - 1]), folder);
    }

    /// <summary>
    /// Lists one folder inside a shared folder (see <see cref="ISharedFolders.ListFilesAsync"/>).
    /// Every entry is resolved like a path would be, and left out unless an agent could use it.
    /// </summary>
    public static SharedListing List(AgentPath path, SharedFolder folder, SharedFolderRules rules, int maxEntries)
    {
        var display = path.Segments.Count == 0 ? folder.Name : path.Display;
        var root = ResolveRoot(folder, rules);

        var directory = root;
        if (path.Segments.Count > 0)
        {
            var candidate = Join(root.FinalPath, path.Segments, path.Segments.Count);
            if (!FileSystemPaths.TryResolve(candidate, out directory))
            {
                throw FileSystemPaths.EntryExists(candidate)
                    ? LeadsOutside(display, folder.Name)
                    : Usage($"'{display}' does not exist.");
            }

            if (!FileSystemPaths.IsSameOrInside(directory.FinalPath, root.FinalPath, StringComparison.Ordinal))
            {
                throw LeadsOutside(display, folder.Name);
            }

            if (!directory.IsDirectory)
            {
                throw Usage($"'{display}' is a file, not a folder.");
            }
        }

        var entries = new List<SharedEntry>();
        var truncated = false;
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false };
        foreach (var info in new DirectoryInfo(directory.FinalPath).EnumerateFileSystemInfos("*", options))
        {
            var entry = Usable(info, root.FinalPath);
            if (entry is null)
            {
                continue;
            }

            if (entries.Count >= maxEntries)
            {
                truncated = true;
                break;
            }

            entries.Add(entry);
        }

        var sorted = entries
            .OrderBy(e => e.Kind == SharedEntryKind.Folder ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new SharedListing(display, sorted, truncated);
    }

    /// <summary>The entry as an agent would see it, or null when it could not use it.</summary>
    private static SharedEntry? Usable(FileSystemInfo info, string rootFinalPath)
    {
        try
        {
            AgentPathParser.CheckSegment(info.Name);
        }
        catch (LocalMcpException)
        {
            return null;
        }

        if (!FileSystemPaths.TryResolve(info.FullName, out var target)
            || !FileSystemPaths.IsSameOrInside(target.FinalPath, rootFinalPath, StringComparison.Ordinal))
        {
            return null;
        }

        if (target.IsDirectory)
        {
            return new SharedEntry(info.Name, SharedEntryKind.Folder, null, new DateTimeOffset(Directory.GetLastWriteTimeUtc(target.FinalPath), TimeSpan.Zero));
        }

        if (target.LinkCount > 1)
        {
            return null;
        }

        var file = new FileInfo(target.FinalPath);
        return new SharedEntry(info.Name, SharedEntryKind.File, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
    }

    /// <summary>The shared folder's own final path, re-checked against the sharing rules.</summary>
    private static FileTarget ResolveRoot(SharedFolder folder, SharedFolderRules rules)
    {
        if (!rules.TryGetFullPath(folder.Path, out var fullPath) || !FileSystemPaths.TryResolve(fullPath, out var root) || !root.IsDirectory)
        {
            throw Usage($"The shared folder '{folder.Name}' is not available right now: its folder is missing or cannot be opened.");
        }

        if (rules.CheckLocation(root.FinalPath, ProjectPaths.IsProjectRelative(folder.Path)) is not null)
        {
            throw Usage($"The shared folder '{folder.Name}' cannot be used: it now leads to a location that may not be shared. The user can check it in the app.");
        }

        return root;
    }

    private static string Join(string root, IReadOnlyList<string> segments, int count)
    {
        var result = root;
        for (var i = 0; i < count; i++)
        {
            result = Path.Join(result, segments[i]);
        }

        return result;
    }

    private static LocalMcpException LeadsOutside(string display, string folderName) => Usage(
        $"'{display}' goes through a link that leads outside the shared folder '{folderName}' or cannot be followed. Only files inside the folder can be used.");

    private static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
}
