using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// Finds an agent program: the path the user chose wins (and only it is used when set);
/// otherwise the app's own downloaded copy, the folders of <c>PATH</c> (absolute entries only),
/// the winget links folder (<c>%LOCALAPPDATA%\Microsoft\WinGet\Links</c>) and the provider's
/// usual install folders. Whatever is found is checked for its signature before every start.
/// </summary>
internal sealed class AgentLocator
{
    private readonly Func<string?> _pathVariable;
    private readonly string _localAppData;
    private readonly IReadOnlyList<string> _programFiles;

    public AgentLocator(AppPaths paths)
        : this(
            paths,
            () => Environment.GetEnvironmentVariable("PATH"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)])
    {
    }

    /// <summary>For tests: a fixed PATH, local app data folder and program folders.</summary>
    public AgentLocator(AppPaths paths, Func<string?> pathVariable, string localAppData, IReadOnlyList<string> programFiles)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ToolsDirectory = Path.Combine(paths.DataDirectory, "tunnels");
        _pathVariable = pathVariable;
        _localAppData = localAppData;
        _programFiles = programFiles;
    }

    /// <summary>
    /// The app's folder for agent configs and the downloaded cloudflared, under
    /// <see cref="AppPaths.DataDirectory"/>. Unlike the tunnel settings and tokens it is not in
    /// <see cref="AppPaths.MachineDirectory"/>: the configs are fixed text without secrets,
    /// written again at every start, and the program is checked for its signature before every
    /// start, so in a portable copy the folder may travel.
    /// </summary>
    public string ToolsDirectory { get; }

    /// <summary>Where the downloaded cloudflared is kept.</summary>
    public string DownloadedCloudflared => Path.Combine(ToolsDirectory, "cloudflared", "cloudflared.exe");

    public string WingetLinks => Path.Combine(_localAppData, "Microsoft", "WinGet", "Links");

    /// <summary>The program <paramref name="exeName"/>, or null when it is not found.</summary>
    /// <param name="exeName">File name, e.g. <c>ngrok.exe</c>.</param>
    /// <param name="configured">The path the user chose; when set, only it is considered.</param>
    /// <param name="first">Candidates tried before PATH (the app's own copy).</param>
    /// <param name="installFolder">A folder name under Program Files the provider's installer uses, or null.</param>
    public string? Find(string exeName, string? configured, IEnumerable<string> first, string? installFolder)
    {
        if (configured is not null)
        {
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;
        }

        foreach (var candidate in Candidates(exeName, first, installFolder))
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private IEnumerable<string> Candidates(string exeName, IEnumerable<string> first, string? installFolder)
    {
        foreach (var path in first)
        {
            yield return path;
        }

        foreach (var entry in (_pathVariable() ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = entry.Trim('"');
            if (dir.Length > 0 && Path.IsPathFullyQualified(dir) && dir.IndexOfAny(Path.GetInvalidPathChars()) < 0)
            {
                yield return Path.Combine(dir, exeName);
            }
        }

        if (_localAppData.Length > 0)
        {
            yield return Path.Combine(WingetLinks, exeName);
        }

        if (installFolder is not null)
        {
            foreach (var root in _programFiles.Where(p => !string.IsNullOrEmpty(p)))
            {
                yield return Path.Combine(root, installFolder, exeName);
            }
        }
    }
}
