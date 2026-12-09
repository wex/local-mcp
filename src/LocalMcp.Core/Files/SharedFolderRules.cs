using LocalMcp.Core.Contracts;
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

    public static string NameRule =>
        $"Use 1-{MaxNameLength} characters: letters A-Z, digits, '.', '_' and '-', with at least one letter or digit.";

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
            return "A whole drive or network share cannot be shared. Choose a folder on it.";
        }

        // The folder itself or anything containing it; folders inside are fine. Checked first
        // because "this is your user profile" is the clearer answer when both rules apply.
        var broad = BroadFolders().ToList();
        foreach (var (path, label) in broad)
        {
            if (string.Equals(folder, path, comparison))
            {
                return $"This folder is {label}, which is too broad to share. Choose a folder inside it.";
            }
        }

        foreach (var (path, label) in broad)
        {
            if (FileSystemPaths.IsSameOrInside(path, folder, comparison))
            {
                return $"This folder contains {label}, which is too broad to share. Choose a narrower folder.";
            }
        }

        // Neither the folder itself, anything inside it, nor anything containing it.
        foreach (var (path, label) in ProtectedFolders())
        {
            if (FileSystemPaths.IsSameOrInside(folder, path, comparison))
            {
                return $"This folder is {label} or inside it, which cannot be shared.";
            }

            if (FileSystemPaths.IsSameOrInside(path, folder, comparison))
            {
                return $"This folder contains {label}, which cannot be shared. Choose a narrower folder.";
            }
        }

        return null;
    }

    private IEnumerable<(string Path, string Label)> ProtectedFolders()
    {
        yield return (FileSystemPaths.Canonicalize(_paths.SettingsDirectory), "local-mcp's settings folder");
        yield return (FileSystemPaths.Canonicalize(_paths.DataDirectory), "local-mcp's data folder");

        if (Special(Environment.SpecialFolder.Windows) is { } windows)
        {
            yield return (windows, "the Windows folder");
        }
    }

    private static IEnumerable<(string Path, string Label)> BroadFolders()
    {
        (Environment.SpecialFolder Folder, string Label)[] folders =
        [
            (Environment.SpecialFolder.UserProfile, "your user profile folder"),
            (Environment.SpecialFolder.ApplicationData, "your AppData\\Roaming folder"),
            (Environment.SpecialFolder.LocalApplicationData, "your AppData\\Local folder"),
            (Environment.SpecialFolder.ProgramFiles, "the Program Files folder"),
            (Environment.SpecialFolder.ProgramFilesX86, "the Program Files (x86) folder"),
            (Environment.SpecialFolder.CommonApplicationData, "the ProgramData folder"),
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
