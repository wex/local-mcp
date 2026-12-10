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
        "GitHub Copilot's user file, read by VS Code's Copilot harness and by the Copilot CLI. "
        + "Other servers in the file are kept. Start a new Copilot session in VS Code (or restart the CLI) after writing.",
        new AlternateFormat(
            "VS Code's own mcp.json (Local harness)",
            "For VS Code's Local harness, which VS Code has deprecated (removal planned for February 2027). Run \"MCP: Open User Configuration\" "
            + $"in VS Code ({locations.VsCodeUserConfigPath}) and merge this into it.",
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
