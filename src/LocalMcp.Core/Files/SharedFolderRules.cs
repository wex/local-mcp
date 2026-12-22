using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Files;

/// <summary>
/// What may be shared (WP 2B): the name rule of <see cref="SharedFolder.Name"/> and the
/// locations that are refused because sharing them would expose the system, the whole user
/// profile or local-mcp's own settings.
/// </summary>
/// <remarks>
/// In a portable copy (PLAN 7j) local-mcp's own folders are the project folder and everything
/// in it, with one exception: <c>project\files</c> and the folders below it may be shared, by a
/// path relative to the project folder (<see cref="ProjectPaths"/>) so that the share survives
/// a move of the whole folder. The same folder named by an absolute path is refused, and so
/// is a relative path whose final target is anywhere else (a link inside <c>files\</c>).
/// </remarks>
internal sealed class SharedFolderRules
{
    public const int MaxNameLength = 64;

    private readonly AppPaths _paths;

    public SharedFolderRules(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    /// <summary>
    /// <c>[A-Za-z0-9._-]{1,64}</c> with at least one letter or digit, so that a name can never be
    /// <c>.</c>, <c>..</c> or another path-like word.
    /// </summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return false;
        }

        var hasAlphanumeric = false;
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                hasAlphanumeric = true;
            }
            else if (c is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return hasAlphanumeric;
    }

    public static string NameRule => CoreText.Message("Folder.NameRule", MaxNameLength);

    /// <summary>
    /// The full path of a shared folder as it is stored: the path itself, or a project-relative
    /// one resolved against this copy's project folder. False for a relative path in an
    /// installed copy and for one that <see cref="ProjectPaths.TryResolve"/> refuses.
    /// </summary>
    public bool TryGetFullPath(string? storedPath, out string fullPath)
    {
        if (ProjectPaths.IsProjectRelative(storedPath))
        {
            return ProjectPaths.TryResolve(_paths, storedPath, out fullPath);
        }

        fullPath = storedPath ?? string.Empty;
        return Path.IsPathFullyQualified(fullPath);
    }

    /// <summary>
    /// Checks the final (link-resolved) location of a folder. Returns null when it may be
    /// shared, otherwise a sentence for the user saying why not.
    /// </summary>
    /// <param name="finalPath">The folder's final path.</param>
    /// <param name="projectRelative">Whether the folder is stored as a path relative to the project folder.</param>
    public string? CheckLocation(string finalPath, bool projectRelative = false)
    {
        var comparison = FileSystemPaths.PolicyComparison;
        var folder = Path.TrimEndingDirectorySeparator(finalPath);

        // The project's files folder is the only part of a portable project that can be
        // shared, and only by its relative path: that is the form that travels.
        var projectFiles = FileSystemPaths.ProjectFilesFolder(_paths);
        var inProjectFiles = projectFiles is not null && FileSystemPaths.IsSameOrInside(folder, projectFiles, comparison);
        if (projectRelative && !inProjectFiles)
        {
            return CoreText.Message("Folder.LeavesProjectFiles");
        }

        if (inProjectFiles && !projectRelative)
        {
            // The stored form has backslashes on every system (ProjectPaths).
            return CoreText.Message("Folder.UseProjectPath", PortableLayout.FilesFolder + folder[projectFiles!.Length..].Replace(Path.DirectorySeparatorChar, '\\'));
        }

        var root = Path.GetPathRoot(folder);
        if (string.IsNullOrEmpty(root) || string.Equals(Path.TrimEndingDirectorySeparator(root), folder, comparison))
        {
            return CoreText.Message("Folder.WholeDrive");
        }

        // The folder itself or anything containing it; folders inside are fine. Checked first
        // because "this is your user profile" is the clearer answer when both rules apply.
        var broad = BroadFolders().ToList();
        foreach (var (path, label) in broad)
        {
            if (string.Equals(folder, path, comparison))
            {
                return CoreText.Message("Folder.IsBroad", label);
            }
        }

        foreach (var (path, label) in broad)
        {
            if (FileSystemPaths.IsSameOrInside(path, folder, comparison))
            {
                return CoreText.Message("Folder.ContainsBroad", label);
            }
        }

        // Neither the folder itself, anything inside it, nor anything containing it.
        foreach (var (path, label) in ProtectedFolders(includeOwn: !inProjectFiles))
        {
            if (FileSystemPaths.IsSameOrInside(folder, path, comparison))
            {
                return CoreText.Message("Folder.IsProtected", label);
            }

            if (FileSystemPaths.IsSameOrInside(path, folder, comparison))
            {
                return CoreText.Message("Folder.ContainsProtected", label);
            }
        }

        return null;
    }

    /// <param name="includeOwn">False for a folder inside the project's files folder, which local-mcp's own folders contain.</param>
    private IEnumerable<(string Path, string Label)> ProtectedFolders(bool includeOwn)
    {
        if (includeOwn && _paths.IsPortable)
        {
            // The project folder first: the settings folder is inside it, and "the project's
            // own folder" is the answer that fits every part of it.
            yield return (FileSystemPaths.Canonicalize(_paths.DataDirectory), CoreText.Message("Folder.LabelProject"));
            yield return (FileSystemPaths.Canonicalize(_paths.SettingsDirectory), CoreText.Message("Folder.LabelSettings"));

            // The program travels with the project and is started by whoever receives the copy:
            // an agent that could write there could change what runs on the next computer.
            yield return (
                FileSystemPaths.Canonicalize(Path.Combine(_paths.PortableRoot!, PortableLayout.ProgramFolder)),
                CoreText.Message("Folder.LabelProgram"));
        }
        else if (includeOwn)
        {
            yield return (FileSystemPaths.Canonicalize(_paths.SettingsDirectory), CoreText.Message("Folder.LabelSettings"));
            yield return (FileSystemPaths.Canonicalize(_paths.DataDirectory), CoreText.Message("Folder.LabelData"));
        }

        if (Special(Environment.SpecialFolder.Windows) is { } windows)
        {
            yield return (windows, CoreText.Message("Folder.LabelWindows"));
        }
    }

    private static IEnumerable<(string Path, string Label)> BroadFolders()
    {
        (Environment.SpecialFolder Folder, string Label)[] folders =
        [
            (Environment.SpecialFolder.UserProfile, CoreText.Message("Folder.LabelUserProfile")),
            (Environment.SpecialFolder.ApplicationData, CoreText.Message("Folder.LabelRoaming")),
            (Environment.SpecialFolder.LocalApplicationData, CoreText.Message("Folder.LabelLocal")),
            (Environment.SpecialFolder.ProgramFiles, CoreText.Message("Folder.LabelProgramFiles")),
            (Environment.SpecialFolder.ProgramFilesX86, CoreText.Message("Folder.LabelProgramFilesX86")),
            (Environment.SpecialFolder.CommonApplicationData, CoreText.Message("Folder.LabelProgramData")),
        ];

        foreach (var (folder, label) in folders)
        {
            if (Special(folder) is { } path)
            {
                yield return (path, label);
            }
        }
    }

    private static string? Special(Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        var canonical = FileSystemPaths.Canonicalize(path);

        // "/" (some Unix special folders) would make every folder "inside" it.
        return Path.GetPathRoot(canonical) is { } root && string.Equals(root, canonical, StringComparison.Ordinal) ? null : canonical;
    }
}
