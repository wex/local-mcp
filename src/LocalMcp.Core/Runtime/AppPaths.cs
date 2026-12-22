using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Runtime;

/// <summary>
/// Where the app keeps its files (SPEC 8.1, 9.2). Components take an <see cref="AppPaths"/>
/// from DI instead of computing paths, so tests can point everything at a temp folder.
/// An installed copy uses the user's profile folders; a portable copy (PLAN 7j) keeps
/// everything under <c>&lt;root&gt;\project\</c>, next to the program's folder.
/// </summary>
/// <param name="SettingsDirectory">Settings: profiles, API sources, scripts, shared folders. %AppData%\local-mcp, or <c>project\settings</c>.</param>
/// <param name="DataDirectory">Data: activity log, workspaces, the Python runtime. %LocalAppData%\local-mcp, or <c>project</c>.</param>
public sealed record AppPaths(string SettingsDirectory, string DataDirectory)
{
    private readonly string? _machineDirectory;

    /// <summary>
    /// What belongs to one Windows account on one computer and must not travel with a portable
    /// folder: secrets, client tokens, OAuth grants, the local HTTP, remote access, tunnel and
    /// lockout settings, and client policies. In an installed copy it is
    /// <see cref="SettingsDirectory"/>, where those files have always been; in a portable copy
    /// <c>project\machine\&lt;id&gt;</c>, which does not exist on another computer.
    /// </summary>
    public string MachineDirectory
    {
        get => _machineDirectory ?? SettingsDirectory;
        init => _machineDirectory = value;
    }

    /// <summary>The folder that holds <c>current\</c> and <c>project\</c>, or null in an installed copy.</summary>
    public string? PortableRoot { get; init; }

    public bool IsPortable => PortableRoot is not null;

    /// <summary><c>&lt;root&gt;\project</c>, or null in an installed copy.</summary>
    public string? ProjectDirectory => PortableRoot is null ? null : Path.Combine(PortableRoot, PortableLayout.ProjectFolder);

    /// <summary><c>&lt;root&gt;\project\files</c>, the project's own files, or null in an installed copy.</summary>
    public string? ProjectFilesDirectory => ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, PortableLayout.FilesFolder);

    /// <summary><c>&lt;root&gt;\project\project.json</c>, or null in an installed copy.</summary>
    public string? ProjectFilePath => ProjectDirectory is null ? null : Path.Combine(ProjectDirectory, PortableLayout.ProjectFile);

    public static AppPaths ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), WellKnownNames.AppFolder),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), WellKnownNames.AppFolder));

    /// <summary>The paths of a portable copy in <paramref name="root"/> for the account and computer named by <paramref name="machineId"/>.</summary>
    public static AppPaths ForPortable(string root, string machineId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(machineId);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var project = Path.Combine(fullRoot, PortableLayout.ProjectFolder);
        return new AppPaths(Path.Combine(project, PortableLayout.SettingsFolder), project)
        {
            PortableRoot = fullRoot,
            MachineDirectory = Path.Combine(project, PortableLayout.MachineFolder, machineId),
        };
    }

    /// <summary>
    /// The paths for this process: portable when <c>project\project.json</c> exists next to the
    /// program's folder, otherwise the current user's folders.
    /// </summary>
    public static AppPaths Resolve() => Resolve(AppContext.BaseDirectory, MachineIdentity.Current());

    public static AppPaths Resolve(string programDirectory, string machineId)
    {
        var root = FindPortableRoot(programDirectory);
        return root is null ? ForCurrentUser() : ForPortable(root, machineId);
    }

    /// <summary>The parent of <paramref name="programDirectory"/> when it holds <c>project\project.json</c>, else null.</summary>
    public static string? FindPortableRoot(string programDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programDirectory);
        var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory)));
        return root is not null && File.Exists(Path.Combine(root, PortableLayout.ProjectFolder, PortableLayout.ProjectFile))
            ? root
            : null;
    }

    /// <summary>A fresh pair of directories under the temp folder, for tests.</summary>
    public static AppPaths ForTemp()
    {
        var root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
        return new AppPaths(Path.Combine(root, "settings"), Path.Combine(root, "data"));
    }

    public string WorkspacesDirectory => Path.Combine(DataDirectory, "workspaces");

    /// <summary>Saved, named workspaces (SPEC 9.2): kept across sessions, never cleaned up automatically.</summary>
    public string SavedWorkspacesDirectory => Path.Combine(DataDirectory, "workspaces-saved");

    public string LogsDirectory => Path.Combine(DataDirectory, "logs");
}
