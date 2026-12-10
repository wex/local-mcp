using System.IO;
using System.Text.Json.Nodes;
using LocalMcp.App.Features.Clients;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>The VS Code / GitHub Copilot card: the portable mcpServers file, and VS Code's own format for copying.</summary>
public sealed class CopilotClientTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "copilot-" + Guid.NewGuid().ToString("N"));
    private readonly ClientConfigTests.TempLocations _locations;
    private readonly ClientConfigTests.FakeClipboard _clipboard = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    public CopilotClientTests()
    {
        Directory.CreateDirectory(_dir);
        _locations = new ClientConfigTests.TempLocations(
            Path.Combine(_dir, "app", "local-mcp-bridge.exe"),
            Path.Combine(_dir, "Claude", "claude_desktop_config.json"),
            Path.Combine(_dir, ".claude.json"),
            Path.Combine(_dir, ".copilot", "mcp-config.json"),
            Path.Combine(_dir, "Code", "User", "mcp.json"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private ClientSetupViewModel Card() =>
        new ClientsViewModel(_locations, _clipboard, _time).Clients.Single(c => c.Name == "VS Code / GitHub Copilot");

    [Fact]
    public void Shows_the_portable_entry_the_CLI_command_and_VS_Codes_own_format()
    {
        var card = Card();

        Assert.Equal(_locations.CopilotConfigPath, card.ConfigPath);
        var entry = JsonNode.Parse(card.Snippet)!["mcpServers"]!["local-mcp"]!;
        Assert.Equal("stdio", (string?)entry["type"]);
        Assert.Equal(_locations.BridgePath, (string?)entry["command"]);
        Assert.Equal(["--client", "copilot"], entry["args"]!.AsArray().Select(a => (string?)a));
        Assert.Equal(["*"], entry["tools"]!.AsArray().Select(a => (string?)a));
        Assert.Equal($"copilot mcp add local-mcp -- \"{_locations.BridgePath}\" --client copilot", card.Command);

        Assert.True(card.HasAlternate);
        var vscode = JsonNode.Parse(card.Alternate!.Snippet)!;
        Assert.Null(vscode["mcpServers"]);
        var vscodeEntry = vscode["servers"]!["local-mcp"]!;
        Assert.Equal("stdio", (string?)vscodeEntry["type"]);
        Assert.Equal(["--client", "vscode"], vscodeEntry["args"]!.AsArray().Select(a => (string?)a));
        Assert.Contains(_locations.VsCodeUserConfigPath, card.Alternate.Notes, StringComparison.Ordinal);

        card.CopyAlternateCommand.Execute(null);
        Assert.Equal(card.Alternate.Snippet, _clipboard.Text);
        Assert.False(File.Exists(_locations.CopilotConfigPath));
        Assert.False(File.Exists(_locations.VsCodeUserConfigPath));
    }

    [Fact]
    public void Write_merges_into_the_copilot_file_and_keeps_other_servers()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_locations.CopilotConfigPath)!);
        File.WriteAllText(
            _locations.CopilotConfigPath,
            """{ "mcpServers": { "playwright": { "type": "local", "command": "npx", "args": ["@playwright/mcp@latest"], "tools": ["*"] } } }""");
        var card = Card();
        Assert.Equal(ConfigState.NotConfigured, card.State);

        card.WriteCommand.Execute(null);

        Assert.False(card.ResultIsError);
        Assert.Equal(ConfigState.Configured, card.State);
        var servers = JsonNode.Parse(File.ReadAllText(_locations.CopilotConfigPath))!["mcpServers"]!;
        Assert.Equal("npx", (string?)servers["playwright"]!["command"]);
        Assert.Equal(_locations.BridgePath, (string?)servers["local-mcp"]!["command"]);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_locations.CopilotConfigPath)!, "mcp-config.json.local-mcp-backup-*"));
    }

    [Fact]
    public void Copilot_home_moves_the_file()
    {
        Assert.Equal(
            Path.Combine(@"C:\Users\me", ".copilot", "mcp-config.json"),
            DefaultClientConfigLocations.FindCopilotConfig(null, @"C:\Users\me"));
        Assert.Equal(
            Path.Combine(@"C:\Users\me", ".copilot", "mcp-config.json"),
            DefaultClientConfigLocations.FindCopilotConfig("  ", @"C:\Users\me"));
        Assert.Equal(
            Path.Combine(@"D:\copilot", "mcp-config.json"),
            DefaultClientConfigLocations.FindCopilotConfig(@"D:\copilot", @"C:\Users\me"));
    }
}
