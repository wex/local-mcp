using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Runtime;

/// <summary>
/// Where the app keeps its files (SPEC 8.1, 9.2). Components take an <see cref="AppPaths"/>
/// from DI instead of computing paths, so tests can point everything at a temp folder.
/// </summary>
/// <param name="SettingsDirectory">Roaming settings: profiles, secrets, shared folders. %AppData%\local-mcp.</param>
/// <param name="DataDirectory">Machine-local data: activity log, workspaces. %LocalAppData%\local-mcp.</param>
public sealed record AppPaths(string SettingsDirectory, string DataDirectory)
{
    public static AppPaths ForCurrentUser() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), WellKnownNames.AppFolder),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), WellKnownNames.AppFolder));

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
