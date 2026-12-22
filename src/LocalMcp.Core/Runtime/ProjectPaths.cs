using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Runtime;

/// <summary>
/// Paths inside a portable project's <c>files\</c> folder (PLAN 7j, "Project files"). A shared
/// folder or a SQLite database there is stored as a path relative to the project folder
/// (<c>files</c>, <c>files\data\shop.db</c>), so it survives a move of the whole folder. This
/// class only works on the text of paths: it does not touch the file system, so links are for
/// the caller to check (SPEC 8.3).
/// </summary>
public static class ProjectPaths
{
    /// <summary>Windows' rules, whatever system the code runs on.</summary>
    private static readonly System.Buffers.SearchValues<char> InvalidNameChars = System.Buffers.SearchValues.Create("<>:\"/\\|?*");

    /// <summary>
    /// Whether <paramref name="path"/> is written as project-relative: not rooted, and its first
    /// segment is <c>files</c>. Says nothing about whether it is valid; see <see cref="TryResolve"/>.
    /// </summary>
    public static bool IsProjectRelative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
        {
            return false;
        }

        var first = path.Split('\\', '/')[0];
        return string.Equals(first, PortableLayout.FilesFolder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The full path of a project-relative <paramref name="path"/>. False in an installed copy,
    /// and for a path that is rooted, does not start with <c>files</c>, has an empty, <c>.</c> or
    /// <c>..</c> segment, a segment ending in a dot or a space, a control character, or one of
    /// <c>&lt; &gt; : " | ? *</c> (so no drive and no alternate data stream).
    /// </summary>
    public static bool TryResolve(AppPaths paths, string? path, out string fullPath)
    {
        ArgumentNullException.ThrowIfNull(paths);
        fullPath = string.Empty;
        if (paths.ProjectDirectory is not { } project || !IsProjectRelative(path))
        {
            return false;
        }

        var segments = path!.Split('\\', '/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0
                || segment is "." or ".."
                || segment[^1] is '.' or ' '
                || segment.AsSpan().IndexOfAny(InvalidNameChars) >= 0
                || segment.Any(char.IsControl))
            {
                return false;
            }
        }

        fullPath = Path.Combine([project, PortableLayout.FilesFolder, .. segments.Skip(1)]);
        return true;
    }

    /// <summary>
    /// The project-relative form (<c>files\...</c>, backslashes) of a full path that is the
    /// project's <c>files\</c> folder or inside it. False in an installed copy and for any other
    /// path. Compares text, ignoring case.
    /// </summary>
    public static bool TryMakeRelative(AppPaths paths, string? fullPath, out string relative)
    {
        ArgumentNullException.ThrowIfNull(paths);
        relative = string.Empty;
        if (paths.ProjectFilesDirectory is not { } files || string.IsNullOrWhiteSpace(fullPath) || !Path.IsPathFullyQualified(fullPath))
        {
            return false;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        if (string.Equals(full, files, StringComparison.OrdinalIgnoreCase))
        {
            relative = PortableLayout.FilesFolder;
            return true;
        }

        var prefix = files + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        relative = PortableLayout.FilesFolder + "\\" + full[prefix.Length..].Replace('/', '\\');
        return true;
    }
}
