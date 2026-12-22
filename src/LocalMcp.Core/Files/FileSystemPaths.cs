using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Files;

/// <summary>What a path really is once every link on the way has been followed.</summary>
/// <param name="FinalPath">The final path: links, junctions, mount points and 8.3 short names resolved, on-disk letter case (Windows).</param>
/// <param name="IsDirectory">Whether the target is a directory.</param>
/// <param name="LinkCount">Hard links to the target; 1 where the platform cannot tell.</param>
internal readonly record struct FileTarget(string FinalPath, bool IsDirectory, int LinkCount);

/// <summary>
/// Resolves paths to their final targets. On Windows this opens the path (following every
/// link) and asks the opened handle for its name with <c>GetFinalPathNameByHandle</c>, so the
/// answer is what the file system itself resolved. Elsewhere links are followed one segment
/// at a time.
/// </summary>
internal static class FileSystemPaths
{
    private const int MaxLinkDepth = 40;

    /// <summary>
    /// Follows <paramref name="path"/> (fully qualified, already normalised) to its final target.
    /// False when it does not exist, is a dangling link, cannot be opened or is not a file or
    /// directory on a disk (a device, pipe or console).
    /// </summary>
    public static bool TryResolve(string path, out FileTarget target)
    {
        return OperatingSystem.IsWindows() ? TryResolveWindows(path, out target) : TryResolveUnix(path, out target);
    }

    /// <summary>
    /// Whether a directory entry exists at <paramref name="path"/> without following a link in
    /// its last segment: a dangling link exists. Errors other than "not found" count as existing.
    /// </summary>
    public static bool EntryExists(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return EntryExistsWindows(path);
        }

        if (File.Exists(path) || Directory.Exists(path))
        {
            return true;
        }

        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent))
        {
            return false;
        }

        try
        {
            // readlink(2) does not follow the link, so a dangling one is found here.
            return new FileInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// The canonical form of a path that may not exist yet: the final path of its deepest
    /// existing ancestor with the remaining segments appended.
    /// </summary>
    public static string Canonicalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var rest = new Stack<string>();
        var current = full;
        while (true)
        {
            if (TryResolve(current, out var target))
            {
                var result = target.FinalPath;
                while (rest.Count > 0)
                {
                    result = Path.Join(result, rest.Pop());
                }

                return result;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                return full;
            }

            rest.Push(Path.GetFileName(current));
            current = parent;
        }
    }

    /// <summary>
    /// Where a portable project's files folder really is, or null in an installed copy: the
    /// final path of the project folder with <c>files</c> appended. A <c>files</c> that is itself
    /// a link to somewhere else is therefore not the files folder, and what it leads to is
    /// outside it.
    /// </summary>
    public static string? ProjectFilesFolder(AppPaths paths) => paths.ProjectDirectory is { } project
        ? Path.Join(Canonicalize(project), PortableLayout.FilesFolder)
        : null;

    /// <summary>Whether <paramref name="child"/> is <paramref name="parent"/> or below it.</summary>
    public static bool IsSameOrInside(string child, string parent, StringComparison comparison)
    {
        var p = Path.TrimEndingDirectorySeparator(parent);
        var c = Path.TrimEndingDirectorySeparator(child);
        if (string.Equals(c, p, comparison))
        {
            return true;
        }

        return c.Length > p.Length
            && c.StartsWith(p, comparison)
            && (c[p.Length] == Path.DirectorySeparatorChar || p.EndsWith(Path.DirectorySeparatorChar));
    }

    /// <summary>Comparison for policy checks: case-insensitive where the platform usually is.</summary>
    public static StringComparison PolicyComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Adds the <c>\\?\</c> prefix so Win32 neither rewrites the path nor limits its length.</summary>
    internal static string ToExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    /// <summary>Removes the prefix <c>GetFinalPathNameByHandle</c> returns.</summary>
    internal static string FromExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryResolveWindows(string path, out FileTarget target)
    {
        target = default;
        using var handle = NativeMethods.CreateFile(
            ToExtendedPath(path),
            NativeMethods.FileReadAttributes,
            NativeMethods.FileShareAll,
            IntPtr.Zero,
            NativeMethods.OpenExisting,
            NativeMethods.FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return false;
        }

        if (NativeMethods.GetFileType(handle) != NativeMethods.FileTypeDisk
            || !NativeMethods.GetFileInformationByHandle(handle, out var info))
        {
            return false;
        }

        var buffer = new char[512];
        while (true)
        {
            var length = NativeMethods.GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, NativeMethods.FileNameNormalized | NativeMethods.VolumeNameDos);
            if (length == 0)
            {
                return false;
            }

            if (length < buffer.Length)
            {
                var final = FromExtendedPath(new string(buffer, 0, (int)length));
                target = new FileTarget(
                    Path.TrimEndingDirectorySeparator(final),
                    (info.FileAttributes & NativeMethods.FileAttributeDirectory) != 0,
                    (int)Math.Min(info.NumberOfLinks, int.MaxValue));
                return true;
            }

            // Too small: length is the size needed, including the terminator.
            buffer = new char[length];
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool EntryExistsWindows(string path)
    {
        if (NativeMethods.GetFileAttributes(ToExtendedPath(path)) != NativeMethods.InvalidFileAttributes)
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        return error is not (NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound or NativeMethods.ErrorInvalidName
            or NativeMethods.ErrorDirectory or NativeMethods.ErrorBadNetPath or NativeMethods.ErrorBadNetName
            or NativeMethods.ErrorNotReady or NativeMethods.ErrorInvalidDrive);
    }

    private static bool TryResolveUnix(string path, out FileTarget target)
    {
        target = default;
        try
        {
            var final = RealPath(path, 0);
            if (final is null)
            {
                return false;
            }

            if (Directory.Exists(final))
            {
                target = new FileTarget(Path.TrimEndingDirectorySeparator(final), IsDirectory: true, LinkCount: 1);
                return true;
            }

            if (File.Exists(final))
            {
                target = new FileTarget(final, IsDirectory: false, LinkCount: 1);
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>realpath(3): follows every symbolic link, segment by segment. Null when something is missing.</summary>
    private static string? RealPath(string path, int depth)
    {
        if (depth > MaxLinkDepth)
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "/";
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Join(current, segment);
            var link = new FileInfo(next).LinkTarget;
            if (link is not null)
            {
                var resolved = RealPath(Path.IsPathRooted(link) ? link : Path.Join(current, link), depth + 1);
                if (resolved is null)
                {
                    return null;
                }

                current = resolved;
            }
            else if (File.Exists(next) || Directory.Exists(next))
            {
                current = next;
            }
            else
            {
                return null;
            }
        }

        return current;
    }
}
