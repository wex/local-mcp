using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;

namespace LocalMcp.Core.Portable.Export;

/// <summary>A file, or a folder with nothing in it, found by <see cref="PortableTree"/>.</summary>
/// <param name="FullPath">Where it is on disk.</param>
/// <param name="RelativePath">Its path under the tree's root, with forward slashes.</param>
/// <param name="IsDirectory">True for a folder that has nothing to copy in it.</param>
/// <param name="Length">The file's size; 0 for a folder.</param>
internal readonly record struct PortableTreeEntry(string FullPath, string RelativePath, bool IsDirectory, long Length);

/// <summary>
/// Walks a folder for a portable copy (PLAN 7j) without ever following a link: symbolic links,
/// junctions, mount points and every other reparse point are left out, whether they are files
/// or folders, so nothing outside the folder can end up in a copy and no link is written.
/// </summary>
internal static class PortableTree
{
    /// <summary>
    /// The files under <paramref name="root"/>, folder by folder, each folder's entries by name.
    /// A folder with nothing to copy in it comes as one entry of its own, so it exists in the copy.
    /// </summary>
    /// <param name="visibleOnly">
    /// The rules of a shared folder's listing (<see cref="ISharedFolders.ListFilesAsync"/>):
    /// hidden and system entries, names that are not valid path segments, files with several
    /// hard links and folders that cannot be read are left out without a trace. Otherwise
    /// everything is taken, and a folder that cannot be read fails.
    /// </param>
    /// <param name="skipDirectory">Folders (by relative path) to leave out with everything in them.</param>
    public static IEnumerable<PortableTreeEntry> Enumerate(string root, bool visibleOnly, Func<string, bool>? skipDirectory = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            IgnoreInaccessible = visibleOnly,
            AttributesToSkip = visibleOnly
                ? FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
                : FileAttributes.ReparsePoint,
        };
        return Walk(root, string.Empty, visibleOnly, skipDirectory, options, cancellationToken);
    }

    private static IEnumerable<PortableTreeEntry> Walk(string directory, string prefix, bool visibleOnly, Func<string, bool>? skipDirectory, EnumerationOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<FileSystemInfo> children;
        try
        {
            children = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options)];
        }
        catch (DirectoryNotFoundException) when (visibleOnly)
        {
            // Removed while the copy was being made.
            children = [];
        }

        children.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        var any = false;
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // AttributesToSkip already left links out; this is the same rule, checked on what was returned.
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            var isDirectory = (child.Attributes & FileAttributes.Directory) != 0;
            if (visibleOnly && !Visible(child, isDirectory))
            {
                continue;
            }

            var relative = prefix.Length == 0 ? child.Name : prefix + "/" + child.Name;
            if (isDirectory)
            {
                if (skipDirectory?.Invoke(relative) == true)
                {
                    continue;
                }

                any = true;
                foreach (var entry in Walk(child.FullName, relative, visibleOnly, skipDirectory, options, cancellationToken))
                {
                    yield return entry;
                }
            }
            else if (child is FileInfo file)
            {
                any = true;
                yield return new PortableTreeEntry(file.FullName, relative, IsDirectory: false, file.Length);
            }
        }

        if (!any && prefix.Length > 0)
        {
            yield return new PortableTreeEntry(directory, prefix, IsDirectory: true, 0);
        }
    }

    /// <summary>Whether an agent could see the entry in a shared folder's listing.</summary>
    private static bool Visible(FileSystemInfo entry, bool isDirectory)
    {
        if (entry.Name.AsSpan().IndexOfAny('/', '\\', ':') >= 0)
        {
            return false;
        }

        try
        {
            AgentPathParser.CheckSegment(entry.Name);
        }
        catch (LocalMcpException)
        {
            return false;
        }

        if (isDirectory)
        {
            return true;
        }

        // A file with several hard links may also be a file outside the folder (SPEC 8.3).
        return FileSystemPaths.TryResolve(entry.FullName, out var target) && !target.IsDirectory && target.LinkCount <= 1;
    }
}
