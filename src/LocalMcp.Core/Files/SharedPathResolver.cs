using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Files;

/// <summary>
/// The file-system half of <see cref="ISharedFolders.ResolveAsync"/>: takes a path that passed
/// <see cref="AgentPathParser"/> and finds what it really names.
/// </summary>
/// <remarks>
/// <para>The shared folder itself is resolved first (it may be reached through a link) and
/// re-checked against <see cref="SharedFolderRules.CheckLocation"/>, because a link can be
/// retargeted after the user added the folder. The path is then built on that final folder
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

        if (!FileSystemPaths.TryResolve(folder.Path, out var root) || !root.IsDirectory)
        {
            throw Usage($"The shared folder '{folder.Name}' is not available right now: its folder is missing or cannot be opened.");
        }

        if (rules.CheckLocation(root.FinalPath) is not null)
        {
            throw Usage($"The shared folder '{folder.Name}' cannot be used: it now leads to a location that may not be shared. The user can check it in the app.");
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
