using System.IO;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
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
    public const string CopilotLabel = "copilot";
    public const string VsCodeLabel = "vscode";

    public ClientsViewModel(IClientConfigLocations locations, IClipboardService clipboard, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(locations);
        BridgePath = locations.BridgePath;
        BridgeExists = File.Exists(BridgePath);
        Clients =
        [
            new ClientSetupViewModel(ClaudeCode(locations), clipboard, time),
            new ClientSetupViewModel(ClaudeDesktop(locations), clipboard, time),
            new ClientSetupViewModel(Copilot(locations), clipboard, time),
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
        T.Get("Clients.ClaudeCodeNotes"));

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
        T.Get("Clients.ClaudeDesktopNotes"));

    /// <summary>
    /// VS Code and the GitHub Copilot CLI (December 2026). VS Code's docs (MCP configuration
    /// reference) name two formats: the portable <c>mcpServers</c> file of GitHub Copilot,
    /// <c>~/.copilot/mcp-config.json</c> (or <c>$COPILOT_HOME/mcp-config.json</c>), which VS Code's
    /// Copilot harness and the Copilot CLI read directly; and VS Code's own <c>servers</c> format
    /// in <c>.vscode/mcp.json</c> or the profile's <c>mcp.json</c>, used by the Local harness,
    /// which is deprecated and to be removed in February 2027. The app writes the first and
    /// shows the second for copying.
    /// </summary>
    internal static ClientDefinition Copilot(IClientConfigLocations locations) => new(
        "VS Code / GitHub Copilot",
        CopilotLabel,
        locations.CopilotConfigPath,
        new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = locations.BridgePath,
            ["args"] = new JsonArray(WellKnownNames.ClientArgument, CopilotLabel),
            ["tools"] = new JsonArray("*"),
        },
        $"copilot mcp add {WellKnownNames.ServerName} -- \"{locations.BridgePath}\" {WellKnownNames.ClientArgument} {CopilotLabel}",
        T.Get("Clients.CopilotNotes"),
        new AlternateFormat(
            T.Get("Clients.VsCodeAlternateTitle"),
            T.Format("Clients.VsCodeAlternateNotes", locations.VsCodeUserConfigPath),
            McpConfigFile.FormatSnippet(
                WellKnownNames.ServerName,
                new JsonObject
                {
                    ["type"] = "stdio",
                    ["command"] = locations.BridgePath,
                    ["args"] = new JsonArray(WellKnownNames.ClientArgument, VsCodeLabel),
                },
                McpConfigFile.VsCodeServersKey)));
}
