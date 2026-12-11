using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>
/// Resolves the <c>name</c> of <c>localmcp.workspace.import_file</c> to a file inside the run
/// folder (PLAN 7h). Refused: <c>..</c> segments, device and UNC paths, alternate data streams,
/// drive-relative paths, absolute paths outside the run folder, folders, missing files, and any
/// symbolic link or junction (a reparse point) on the way from the run folder to the file.
/// </summary>
/// <remarks>
/// The script runs as the user without a sandbox and could copy any file into its folder;
/// the check keeps imports to what the script itself wrote there, so a mistaken path does not
/// pull in an unrelated file.
/// </remarks>
internal static class RunFiles
{
    private const string Call = "localmcp.workspace.import_file(table, name)";

    /// <param name="runFolder">A full path, as the factory stored it.</param>
    /// <param name="name">Relative to the run folder (the script's working directory), or absolute inside it.</param>
    public static string Resolve(string runFolder, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runFolder)) + Path.DirectorySeparatorChar;
        if (name.Contains('\0', StringComparison.Ordinal))
        {
            throw Refused(name, "is not a valid file name");
        }

        var slashed = name.Replace('/', '\\');
        if (slashed.Split('\\').Any(segment => segment.Trim() == ".."))
        {
            throw Refused(name, "must not contain '..'; name a file in the run folder");
        }

        if (slashed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw Refused(name, "is a network or device path; name a file in the run folder");
        }

        // A colon is allowed only after the drive letter of a fully qualified path: not in
        // "C:file" (relative to a drive's current folder) or "file.csv:stream" (a data stream).
        var colon = slashed.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0 && (colon != 1 || !Path.IsPathFullyQualified(slashed) || slashed.IndexOf(':', 2) >= 0))
        {
            throw Refused(name, "is not a plain file path; name a file in the run folder");
        }

        if (slashed.StartsWith('\\'))
        {
            throw Refused(name, "is relative to the root of a drive; name a file in the run folder");
        }

        var full = Path.GetFullPath(slashed, root);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length == root.Length)
        {
            throw Refused(name, "is outside the run folder; only files the script wrote in its own folder can be imported");
        }

        var current = root.TrimEnd(Path.DirectorySeparatorChar);
        var last = FileAttributes.Directory;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                throw Refused(name, "does not exist in the run folder");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw Refused(name, "cannot be read");
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw Refused(name, "is or passes through a link (a symbolic link or junction); write the file itself in the run folder");
            }

            last = attributes;
        }

        if ((last & FileAttributes.Directory) != 0)
        {
            throw Refused(name, "is a folder, not a file");
        }

        return full;
    }

    private static LocalMcpException Refused(string name, string reason) =>
        new(ErrorCode.Usage, $"{Call}: '{BridgeValues.Shorten(name)}' {reason}.");
}
