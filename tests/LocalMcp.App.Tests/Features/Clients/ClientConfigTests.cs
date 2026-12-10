using System.IO;
using System.Text.Json.Nodes;
using LocalMcp.App.Features.Clients;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

public sealed class ClientConfigTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "clients-" + Guid.NewGuid().ToString("N"));
    private readonly TempLocations _locations;
    private readonly FakeClipboard _clipboard = new();
    private readonly FakeTimeProvider _time = new(Now);

    public ClientConfigTests()
    {
        Directory.CreateDirectory(_dir);
        _locations = new TempLocations(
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

    private static JsonObject Entry(string label) => new()
    {
        ["command"] = @"C:\Program Files\local-mcp\local-mcp-bridge.exe",
        ["args"] = new JsonArray("--client", label),
    };

    private static string[] Backups(string path) =>
        Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".local-mcp-backup-*");

    [Fact]
    public void Merge_keeps_other_keys_and_servers_and_makes_a_backup()
    {
        var path = _locations.ClaudeDesktopConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string original = """
            {
              "globalShortcut": "Ctrl+Space",
              "mcpServers": {
                "filesystem": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-filesystem", "C:\\Users\\Äijä"] }
              },
              "preferences": { "nested": [1, 2.50, true, null] }
            }
            """;
        File.WriteAllText(path, original);

        var result = McpConfigFile.Write(path, "local-mcp", Entry("claude-desktop"), Now);

        Assert.True(result.Changed);
        Assert.NotNull(result.BackupPath);
        Assert.Equal(original, File.ReadAllText(result.BackupPath));
        Assert.Single(Backups(path));

        var text = File.ReadAllText(path);
        var root = JsonNode.Parse(text)!.AsObject();
        Assert.Equal("Ctrl+Space", (string?)root["globalShortcut"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "nested": [1, 2.50, true, null] }"""), root["preferences"]));
        var servers = root["mcpServers"]!.AsObject();
        Assert.Equal("npx", (string?)servers["filesystem"]!["command"]);
        Assert.True(JsonNode.DeepEquals(Entry("claude-desktop"), servers["local-mcp"]));
        Assert.Contains("Äijä", text, StringComparison.Ordinal); // not \u-escaped
        Assert.False(File.Exists(path + ".local-mcp-tmp"));
    }

    [Fact]
    public void Writing_twice_is_idempotent()
    {
        var path = _locations.ClaudeDesktopConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "other": 1 }""");

        Assert.True(McpConfigFile.Write(path, "local-mcp", Entry("claude-desktop"), Now).Changed);
        var afterFirst = File.ReadAllText(path);

        var second = McpConfigFile.Write(path, "local-mcp", Entry("claude-desktop"), Now.AddMinutes(1));

        Assert.False(second.Changed);
        Assert.Null(second.BackupPath);
        Assert.Equal(afterFirst, File.ReadAllText(path));
        Assert.Single(Backups(path));
    }

    [Fact]
    public void Missing_file_is_created_without_a_backup()
    {
        var path = _locations.ClaudeDesktopConfigPath;

        var result = McpConfigFile.Write(path, "local-mcp", Entry("claude-desktop"), Now);

        Assert.True(result.Changed);
        Assert.Null(result.BackupPath);
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.True(JsonNode.DeepEquals(Entry("claude-desktop"), root["mcpServers"]!["local-mcp"]));
    }

    [Fact]
    public void An_outdated_entry_is_replaced_and_backed_up()
    {
        var path = _locations.ClaudeCodeConfigPath;
        File.WriteAllText(path, """{ "mcpServers": { "local-mcp": { "command": "C:\\old\\bridge.exe", "args": [] } }, "numStartups": 12 }""");
        Assert.Equal(ConfigState.Different, McpConfigFile.Inspect(path, "local-mcp", Entry("claude-code")).State);

        McpConfigFile.Write(path, "local-mcp", Entry("claude-code"), Now);

        Assert.Equal(ConfigState.Configured, McpConfigFile.Inspect(path, "local-mcp", Entry("claude-code")).State);
        Assert.Equal(12, (int)JsonNode.Parse(File.ReadAllText(path))!["numStartups"]!);
        Assert.Single(Backups(path));
    }

    [Fact]
    public void Backups_of_the_same_second_do_not_overwrite_each_other()
    {
        var path = _locations.ClaudeCodeConfigPath;
        File.WriteAllText(path, "{}");

        McpConfigFile.Write(path, "local-mcp", Entry("one"), Now);
        McpConfigFile.Write(path, "local-mcp", Entry("two"), Now);

        Assert.Equal(2, Backups(path).Length);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{ "mcpServers": [] }""")]
    public void Unusable_file_is_left_untouched(string content)
    {
        var path = _locations.ClaudeCodeConfigPath;
        File.WriteAllText(path, content);

        Assert.Throws<InvalidDataException>(() => McpConfigFile.Write(path, "local-mcp", Entry("claude-code"), Now));

        Assert.Equal(content, File.ReadAllText(path));
        Assert.Empty(Backups(path));
    }

    [Fact]
    public void Comments_and_trailing_commas_are_accepted()
    {
        var path = _locations.ClaudeDesktopConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\n  // note\n  \"a\": 1,\n}");

        McpConfigFile.Write(path, "local-mcp", Entry("claude-desktop"), Now);

        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(path))!["a"]!);
    }

    [Fact]
    public void Inspect_reports_each_state()
    {
        var path = _locations.ClaudeCodeConfigPath;
        Assert.Equal(ConfigState.NoFile, McpConfigFile.Inspect(path, "local-mcp", Entry("x")).State);
        File.WriteAllText(path, """{ "mcpServers": {} }""");
        Assert.Equal(ConfigState.NotConfigured, McpConfigFile.Inspect(path, "local-mcp", Entry("x")).State);
        File.WriteAllText(path, "nope");
        var (state, error) = McpConfigFile.Inspect(path, "local-mcp", Entry("x"));
        Assert.Equal(ConfigState.Unreadable, state);
        Assert.NotNull(error);
    }

    [Fact]
    public void View_model_shows_bridge_configuration_for_both_clients_without_writing()
    {
        var vm = new ClientsViewModel(_locations, _clipboard, _time);

        Assert.False(vm.BridgeExists);
        Assert.Equal(_locations.BridgePath, vm.BridgePath);
        var code = vm.Clients.Single(c => c.Name == "Claude Code");
        var desktop = vm.Clients.Single(c => c.Name == "Claude Desktop");

        var codeEntry = JsonNode.Parse(code.Snippet)!["mcpServers"]!["local-mcp"]!;
        Assert.Equal("stdio", (string?)codeEntry["type"]);
        Assert.Equal(_locations.BridgePath, (string?)codeEntry["command"]);
        Assert.Equal(["--client", "claude-code"], codeEntry["args"]!.AsArray().Select(a => (string?)a));
        Assert.Equal(
            $"claude mcp add --transport stdio --scope user local-mcp -- \"{_locations.BridgePath}\" --client claude-code",
            code.Command);

        var desktopEntry = JsonNode.Parse(desktop.Snippet)!["mcpServers"]!["local-mcp"]!;
        Assert.Equal(_locations.BridgePath, (string?)desktopEntry["command"]);
        Assert.Equal(["--client", "claude-desktop"], desktopEntry["args"]!.AsArray().Select(a => (string?)a));
        Assert.False(desktop.HasCommand);

        Assert.Equal(ConfigState.NoFile, code.State);
        Assert.Equal(ConfigState.NoFile, desktop.State);
        Assert.False(File.Exists(_locations.ClaudeCodeConfigPath));
        Assert.False(File.Exists(_locations.ClaudeDesktopConfigPath));
    }

    [Fact]
    public void Write_command_writes_merges_and_reports()
    {
        File.WriteAllText(_locations.ClaudeCodeConfigPath, """{ "projects": { "C:/src": { "allowedTools": [] } } }""");
        var vm = new ClientsViewModel(_locations, _clipboard, _time);
        var code = vm.Clients.Single(c => c.Name == "Claude Code");
        Assert.Equal(ConfigState.NotConfigured, code.State);

        code.WriteCommand.Execute(null);

        Assert.False(code.ResultIsError);
        Assert.Contains("previous file was saved", code.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(ConfigState.Configured, code.State);
        var root = JsonNode.Parse(File.ReadAllText(_locations.ClaudeCodeConfigPath))!;
        Assert.NotNull(root["projects"]!["C:/src"]);
        Assert.Equal(_locations.BridgePath, (string?)root["mcpServers"]!["local-mcp"]!["command"]);

        code.WriteCommand.Execute(null);
        Assert.Equal("Already configured; the file was not changed.", code.ResultMessage);

        var desktop = vm.Clients.Single(c => c.Name == "Claude Desktop");
        desktop.WriteCommand.Execute(null);
        Assert.Contains("Created", desktop.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(ConfigState.Configured, desktop.State);
    }

    [Fact]
    public void Write_command_reports_an_unusable_file()
    {
        File.WriteAllText(_locations.ClaudeCodeConfigPath, "{ broken");
        var vm = new ClientsViewModel(_locations, _clipboard, _time);
        var code = vm.Clients.Single(c => c.Name == "Claude Code");
        Assert.Equal(ConfigState.Unreadable, code.State);

        code.WriteCommand.Execute(null);

        Assert.True(code.ResultIsError);
        Assert.StartsWith("Nothing was written", code.ResultMessage, StringComparison.Ordinal);
        Assert.Equal("{ broken", File.ReadAllText(_locations.ClaudeCodeConfigPath));
    }

    [Fact]
    public void Copy_commands_put_text_on_the_clipboard()
    {
        var vm = new ClientsViewModel(_locations, _clipboard, _time);
        var code = vm.Clients.Single(c => c.Name == "Claude Code");

        code.CopyCommandCommand.Execute(null);
        Assert.Equal(code.Command, _clipboard.Text);

        code.CopySnippetCommand.Execute(null);
        Assert.Equal(code.Snippet, _clipboard.Text);
    }

    [Fact]
    public void Claude_desktop_config_is_the_file_the_packaged_app_reads()
    {
        var appData = Path.Combine(_dir, "Roaming");
        var localAppData = Path.Combine(_dir, "Local");
        var plain = Path.Combine(appData, "Claude", "claude_desktop_config.json");

        Assert.Equal(plain, DefaultClientConfigLocations.FindClaudeDesktopConfig(appData, localAppData));

        // A package folder without the redirected Claude folder does not count.
        var package = Path.Combine(localAppData, "Packages", "Claude_pzs8sxrjxfjjc");
        Directory.CreateDirectory(package);
        Assert.Equal(plain, DefaultClientConfigLocations.FindClaudeDesktopConfig(appData, localAppData));

        // No file anywhere yet: a new file goes where the packaged app would create it.
        var redirected = Path.Combine(package, "LocalCache", "Roaming", "Claude");
        Directory.CreateDirectory(redirected);
        var packaged = Path.Combine(redirected, "claude_desktop_config.json");
        Assert.Equal(packaged, DefaultClientConfigLocations.FindClaudeDesktopConfig(appData, localAppData));

        // Only the real file exists: the packaged app reads it, so it is the one to change.
        Directory.CreateDirectory(Path.GetDirectoryName(plain)!);
        File.WriteAllText(plain, "{}");
        Assert.Equal(plain, DefaultClientConfigLocations.FindClaudeDesktopConfig(appData, localAppData));

        // A private copy exists: the packaged app reads that one first.
        File.WriteAllText(packaged, "{}");
        Assert.Equal(packaged, DefaultClientConfigLocations.FindClaudeDesktopConfig(appData, localAppData));
    }

    internal sealed record TempLocations(
        string BridgePath,
        string ClaudeDesktopConfigPath,
        string ClaudeCodeConfigPath,
        string CopilotConfigPath,
        string VsCodeUserConfigPath)
        : IClientConfigLocations;

    internal sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public void SetText(string text) => Text = text;
    }
}
