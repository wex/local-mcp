using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Files;

/// <summary>
/// What may be shared (WP 2B): the name rule of <see cref="SharedFolder.Name"/> and the
/// locations that are refused because sharing them would expose the system, the whole user
/// profile or local-mcp's own settings.
/// </summary>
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
    /// Checks the final (link-resolved) location of a folder. Returns null when it may be
    /// shared, otherwise a sentence for the user saying why not.
    /// </summary>
    public string? CheckLocation(string finalPath)
    {
        var comparison = FileSystemPaths.PolicyComparison;
        var folder = Path.TrimEndingDirectorySeparator(finalPath);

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
        foreach (var (path, label) in ProtectedFolders())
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

    private IEnumerable<(string Path, string Label)> ProtectedFolders()
    {
        yield return (FileSystemPaths.Canonicalize(_paths.SettingsDirectory), CoreText.Message("Folder.LabelSettings"));
        yield return (FileSystemPaths.Canonicalize(_paths.DataDirectory), CoreText.Message("Folder.LabelData"));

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
