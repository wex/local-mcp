using System.IO;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// Where the client configuration files and the bridge are. Behind an interface so tests
/// point at temp files and never touch the real ones.
/// </summary>
internal interface IClientConfigLocations
{
    /// <summary>The bridge executable the clients launch (SPEC 4.1).</summary>
    string BridgePath { get; }

    /// <summary>
    /// Claude Desktop: <c>%APPDATA%\Claude\claude_desktop_config.json</c>, or the MSIX
    /// package's private copy of that folder when Claude Desktop is installed as a package.
    /// </summary>
    string ClaudeDesktopConfigPath { get; }

    /// <summary>Claude Code user scope: <c>%USERPROFILE%\.claude.json</c>.</summary>
    string ClaudeCodeConfigPath { get; }
}

internal sealed class DefaultClientConfigLocations : IClientConfigLocations
{
    /// <summary>Assembly name of LocalMcp.Bridge. Not in WellKnownNames yet (see the WP 1K report).</summary>
    internal const string BridgeExecutable = WellKnownNames.BridgeExecutable;

    public string BridgePath { get; } = Path.Combine(AppContext.BaseDirectory, BridgeExecutable);

    private const string DesktopConfigFile = "claude_desktop_config.json";

    public string ClaudeDesktopConfigPath { get; } = FindClaudeDesktopConfig(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public string ClaudeCodeConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");

    /// <summary>
    /// The file Claude Desktop reads. The Windows build ships as an MSIX package, and for a
    /// packaged app Windows opens a file from the package's private copy of %APPDATA%
    /// (<c>%LOCALAPPDATA%\Packages\&lt;package&gt;\LocalCache\Roaming</c>) first and from the
    /// real %APPDATA% only when there is no private copy; since Windows 10 1903, files that
    /// already exist in the real %APPDATA% are changed in place and only new files go to the
    /// private copy (learn.microsoft.com, "Behind the scenes of your packaged desktop
    /// application"). So: the package's file if it exists; else the real file if it exists
    /// (writing a new private copy would hide the user's other servers); else, for a new
    /// file, the package folder when the package has one, as Claude itself would create it.
    /// </summary>
    internal static string FindClaudeDesktopConfig(string appData, string localAppData)
    {
        var plain = Path.Combine(appData, "Claude", DesktopConfigFile);
        string? packagedNew = null;
        var packages = Path.Combine(localAppData, "Packages");
        if (Directory.Exists(packages))
        {
            foreach (var package in Directory.EnumerateDirectories(packages, "Claude_*").Order(StringComparer.OrdinalIgnoreCase))
            {
                var folder = Path.Combine(package, "LocalCache", "Roaming", "Claude");
                var file = Path.Combine(folder, DesktopConfigFile);
                if (File.Exists(file))
                {
                    return file;
                }

                if (packagedNew is null && Directory.Exists(folder))
                {
                    packagedNew = file;
                }
            }
        }

        return File.Exists(plain) ? plain : packagedNew ?? plain;
    }
}
