using System.IO;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The "Connect a client" page (SPEC 10): shows, for each supported client, the
/// configuration that launches the bridge, and writes it only when the user clicks.
/// </summary>
internal sealed partial class ClientsViewModel : ObservableObject
{
    public const string ClaudeCodeLabel = "claude-code";
    public const string ClaudeDesktopLabel = "claude-desktop";

    public ClientsViewModel(IClientConfigLocations locations, IClipboardService clipboard, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(locations);
        BridgePath = locations.BridgePath;
        BridgeExists = File.Exists(BridgePath);
        Clients =
        [
            new ClientSetupViewModel(ClaudeCode(locations), clipboard, time),
            new ClientSetupViewModel(ClaudeDesktop(locations), clipboard, time),
        ];
    }

    public string BridgePath { get; }

    public bool BridgeExists { get; }

    public IReadOnlyList<ClientSetupViewModel> Clients { get; }

    [RelayCommand]
    private void RefreshStatus()
    {
        foreach (var client in Clients)
        {
            client.RefreshStatus();
        }
    }

    internal static ClientDefinition ClaudeCode(IClientConfigLocations locations) => new(
        "Claude Code",
        ClaudeCodeLabel,
        locations.ClaudeCodeConfigPath,
        new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = locations.BridgePath,
            ["args"] = new JsonArray(WellKnownNames.ClientArgument, ClaudeCodeLabel),
            ["env"] = new JsonObject(),
        },
        $"claude mcp add --transport stdio --scope user {WellKnownNames.ServerName} -- \"{locations.BridgePath}\" {WellKnownNames.ClientArgument} {ClaudeCodeLabel}",
        "Added in user scope, so every project sees it. Claude Code rewrites this file while it runs: "
        + "quit every Claude Code session before writing, or run the command below instead (the safer way).");

    internal static ClientDefinition ClaudeDesktop(IClientConfigLocations locations) => new(
        "Claude Desktop",
        ClaudeDesktopLabel,
        locations.ClaudeDesktopConfigPath,
        new JsonObject
        {
            ["command"] = locations.BridgePath,
            ["args"] = new JsonArray(WellKnownNames.ClientArgument, ClaudeDesktopLabel),
        },
        null,
        "Quit Claude Desktop (also from the tray) before writing, then start it again. Other servers in the file are kept.");
}
