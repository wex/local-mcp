using System.IO;
using System.Text.Json.Nodes;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Transport.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>
/// The Clients page notices a client whose <c>local-mcp</c> entry launches another copy's bridge
/// or one that no longer exists, and the write action fixes it (PLAN 7j). Every file is a temp
/// file behind <see cref="IClientConfigLocations"/>; the user's own client files are never touched.
/// </summary>
public sealed class BridgePathCheckTests : IDisposable
{
    private const string ClaudeCode = "Claude Code";
    private const string ClaudeDesktop = "Claude Desktop";
    private const string Copilot = "VS Code / GitHub Copilot";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "bridge-check-" + Guid.NewGuid().ToString("N"));
    private readonly ClientConfigTests.TempLocations _locations;
    private readonly ClientConfigTests.FakeClipboard _clipboard = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));

    public BridgePathCheckTests()
    {
        Directory.CreateDirectory(_dir);
        _locations = new ClientConfigTests.TempLocations(
            Path.Combine(_dir, "Sales demo", "current", "LocalMcp.Bridge.exe"),
            Path.Combine(_dir, "Claude", "claude_desktop_config.json"),
            Path.Combine(_dir, ".claude.json"),
            Path.Combine(_dir, ".copilot", "mcp-config.json"),
            Path.Combine(_dir, "Code", "User", "mcp.json"));
        Touch(_locations.BridgePath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(ClaudeCode)]
    [InlineData(ClaudeDesktop)]
    [InlineData(Copilot)]
    public void An_entry_that_launches_another_copys_bridge_is_named_and_writing_fixes_it(string client)
    {
        var other = Path.Combine(_dir, "Other project", "current", "LocalMcp.Bridge.exe");
        Touch(other);
        var path = WriteConfig(client, other);

        var card = Card(client);

        Assert.Equal(ConfigState.Different, card.State);
        Assert.Equal(BridgeProblem.OtherCopy, card.BridgeProblem);
        Assert.Equal(other, card.ConfiguredBridgePath);
        Assert.Equal(
            $"The 'local-mcp' entry points to another copy of local-mcp: {other}. When no local-mcp is running, the client starts that copy. Writing makes it point to this copy.",
            card.StatusText);

        card.WriteCommand.Execute(null);

        Assert.False(card.ResultIsError);
        Assert.Equal(ConfigState.Configured, card.State);
        Assert.Equal(BridgeProblem.None, card.BridgeProblem);
        Assert.Null(card.ConfiguredBridgePath);
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(_locations.BridgePath, (string?)root["mcpServers"]!["local-mcp"]!["command"]);
        Assert.Equal("npx", (string?)root["mcpServers"]!["other"]!["command"]); // the rest of the file is kept
        Assert.Equal(7, (int)root["numStartups"]!);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".local-mcp-backup-*"));
    }

    [Theory]
    [InlineData(ClaudeCode)]
    [InlineData(ClaudeDesktop)]
    [InlineData(Copilot)]
    public void An_entry_that_names_a_bridge_that_is_gone_is_reported_and_writing_fixes_it(string client)
    {
        // The folder was moved or deleted after the client was set up.
        var gone = Path.Combine(_dir, "Moved away", "current", "LocalMcp.Bridge.exe");
        WriteConfig(client, gone);

        var card = Card(client);

        Assert.Equal(ConfigState.Different, card.State);
        Assert.Equal(BridgeProblem.Missing, card.BridgeProblem);
        Assert.Equal(gone, card.ConfiguredBridgePath);
        Assert.Equal(
            $"The bridge the 'local-mcp' entry names is missing: {gone}. The client cannot start local-mcp until the configuration is written again.",
            card.StatusText);

        card.WriteCommand.Execute(null);

        Assert.Equal(ConfigState.Configured, card.State);
        Assert.Equal(BridgeProblem.None, card.BridgeProblem);
        Assert.StartsWith("Configured.", card.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Check_again_sees_a_copy_that_has_since_gone()
    {
        var other = Path.Combine(_dir, "Other project", "current", "LocalMcp.Bridge.exe");
        Touch(other);
        WriteConfig(ClaudeDesktop, other);
        var vm = new ClientsViewModel(_locations, _clipboard, _time);
        var card = vm.Clients.Single(c => c.Name == ClaudeDesktop);
        Assert.Equal(BridgeProblem.OtherCopy, card.BridgeProblem);

        File.Delete(other);
        vm.RefreshStatusCommand.Execute(null);

        Assert.Equal(BridgeProblem.Missing, card.BridgeProblem);
    }

    [Fact]
    public void The_same_bridge_written_in_another_case_or_with_other_separators_is_configured()
    {
        var rewritten = _locations.BridgePath.ToUpperInvariant().Replace('\\', '/');
        Assert.NotEqual(_locations.BridgePath, rewritten);
        var path = WriteConfig(ClaudeDesktop, rewritten);
        var before = File.ReadAllText(path);

        var card = Card(ClaudeDesktop);

        Assert.Equal(ConfigState.Configured, card.State);
        Assert.Equal(BridgeProblem.None, card.BridgeProblem);
        Assert.Null(card.ConfiguredBridgePath);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void The_same_bridge_with_other_arguments_is_only_different()
    {
        var path = _locations.ClaudeDesktopConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["local-mcp"] = new JsonObject { ["command"] = _locations.BridgePath.ToUpperInvariant(), ["args"] = new JsonArray("--client", "something-else") },
            },
        }.ToJsonString());

        var card = Card(ClaudeDesktop);

        Assert.Equal(ConfigState.Different, card.State);
        Assert.Equal(BridgeProblem.None, card.BridgeProblem);
        Assert.Equal("An entry named 'local-mcp' exists but launches something else. Writing replaces it.", card.StatusText);
    }

    [Theory]
    [InlineData("""{ "command": "npx", "args": ["some-wrapper"] }""")]
    [InlineData("""{ "command": "current\\LocalMcp.Bridge.exe" }""")]
    [InlineData("""{ "command": 5 }""")]
    [InlineData("""{ "command": "   " }""")]
    [InlineData("""{ "url": "http://127.0.0.1:47821/mcp" }""")]
    [InlineData("\"a string\"")]
    [InlineData("[1, 2]")]
    public void An_entry_without_a_full_bridge_path_is_only_different(string entry)
    {
        var path = _locations.ClaudeCodeConfigPath;
        File.WriteAllText(path, $$"""{ "mcpServers": { "local-mcp": {{entry}} } }""");

        var card = Card(ClaudeCode);

        Assert.Equal(ConfigState.Different, card.State);
        Assert.Equal(BridgeProblem.None, card.BridgeProblem);
        Assert.Null(card.ConfiguredBridgePath);
    }

    [Fact]
    public void A_bridge_on_a_network_path_is_another_copy_and_its_existence_is_not_asked()
    {
        // Asking a server that is away can take many seconds, and the page reads on the UI thread.
        const string Unc = @"\\localmcp-no-such-host.invalid\share\local-mcp\current\LocalMcp.Bridge.exe";
        WriteConfig(ClaudeDesktop, Unc);
        var started = System.Diagnostics.Stopwatch.StartNew();

        var card = Card(ClaudeDesktop);

        Assert.Equal(BridgeProblem.OtherCopy, card.BridgeProblem);
        Assert.Equal(Unc, card.ConfiguredBridgePath);
        Assert.False(McpConfigFile.CanCheckExistence(Unc));
        Assert.True(McpConfigFile.CanCheckExistence(_locations.BridgePath));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"Reading took {started.Elapsed}.");
    }

    [Theory]
    [InlineData(ClaudeCode)]
    [InlineData(ClaudeDesktop)]
    [InlineData(Copilot)]
    public void Reading_never_changes_a_clients_file(string client)
    {
        var path = WriteConfig(client, Path.Combine(_dir, "Moved away", "current", "LocalMcp.Bridge.exe"));
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        var before = File.ReadAllBytes(path);
        var folderBefore = Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!);

        var vm = new ClientsViewModel(_locations, _clipboard, _time);
        vm.RefreshStatusCommand.Execute(null);
        vm.RefreshStatusCommand.Execute(null);

        Assert.Equal(BridgeProblem.Missing, vm.Clients.Single(c => c.Name == client).BridgeProblem);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal(folderBefore, Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!)); // no backup, no temp file
    }

    [Fact]
    public void A_missing_or_malformed_file_is_tolerated()
    {
        File.WriteAllText(_locations.ClaudeCodeConfigPath, """{ "mcpServers": { "local-mcp": { "command": "C:\\old\\""");
        Directory.CreateDirectory(Path.GetDirectoryName(_locations.CopilotConfigPath)!);
        File.WriteAllText(_locations.CopilotConfigPath, """{ "mcpServers": "not an object" }""");

        var vm = new ClientsViewModel(_locations, _clipboard, _time);

        var code = vm.Clients.Single(c => c.Name == ClaudeCode);
        Assert.Equal(ConfigState.Unreadable, code.State);
        Assert.Equal(BridgeProblem.None, code.BridgeProblem);
        Assert.StartsWith("The file could not be read:", code.StatusText, StringComparison.Ordinal);

        var desktop = vm.Clients.Single(c => c.Name == ClaudeDesktop);
        Assert.Equal(ConfigState.NoFile, desktop.State);
        Assert.Equal(BridgeProblem.None, desktop.BridgeProblem);
        Assert.False(File.Exists(_locations.ClaudeDesktopConfigPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(_locations.ClaudeDesktopConfigPath)));

        var copilot = vm.Clients.Single(c => c.Name == Copilot);
        Assert.Equal(ConfigState.NotConfigured, copilot.State);
        Assert.Equal(BridgeProblem.None, copilot.BridgeProblem);
    }

    [Theory]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", @"c:\apps\LOCAL-MCP\current\localmcp.bridge.exe", true)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", "C:/Apps/local-mcp/current/LocalMcp.Bridge.exe", true)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", @"C:\Apps\\local-mcp\current\.\LocalMcp.Bridge.exe", true)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", @"C:\Apps\local-mcp\other\..\current\LocalMcp.Bridge.exe", true)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", @"  C:\Apps\local-mcp\current\LocalMcp.Bridge.exe ", true)]
    [InlineData(@"\\server\share\current\LocalMcp.Bridge.exe", "//SERVER/share/current/LocalMcp.Bridge.exe", true)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", @"D:\Apps\local-mcp\current\LocalMcp.Bridge.exe", false)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", @"C:\Apps\local-mcp 2\current\LocalMcp.Bridge.exe", false)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", "LocalMcp.Bridge.exe", false)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", "", false)]
    [InlineData(@"C:\Apps\local-mcp\current\LocalMcp.Bridge.exe", null, false)]
    [InlineData(null, null, false)]
    public void Paths_are_compared_without_regard_to_case_and_separators(string? first, string? second, bool same)
    {
        Assert.Equal(same, McpConfigFile.SamePath(first, second));
        Assert.Equal(same, McpConfigFile.SamePath(second, first));
    }

    [Fact]
    public void A_portable_copy_says_that_the_bridge_moves_with_the_folder()
    {
        var portable = AppPaths.ForPortable(Path.Combine(_dir, "Sales demo"), "machine-a");

        var vm = new ClientsViewModel(_locations, _clipboard, _time, portable);

        Assert.True(vm.IsPortable);
        Assert.Equal(
            "This is a portable copy: the bridge's path changes when the folder is moved or renamed. Write each client's configuration again after that. This page says which clients still point to the old place.",
            vm.PortableNote);
        Assert.Equal(_locations.BridgePath, vm.BridgePath);
    }

    [Fact]
    public void An_installed_copy_has_no_such_line()
    {
        Assert.Null(new ClientsViewModel(_locations, _clipboard, _time).PortableNote);

        var installed = new ClientsViewModel(_locations, _clipboard, _time, AppPaths.ForTemp());
        Assert.False(installed.IsPortable);
        Assert.Null(installed.PortableNote);
    }

    [Fact]
    public void The_page_shows_the_line_under_the_bridge_path_only_in_a_portable_copy() => ShellTestSupport.RunOnSta(() =>
    {
        var portable = AppPaths.ForPortable(Path.Combine(_dir, "Sales demo"), "machine-a");
        var note = new ClientsViewModel(_locations, _clipboard, _time, portable).PortableNote!;

        var shown = RenderedTexts(portable);
        var installed = RenderedTexts(null);

        Assert.Contains(note, shown);
        Assert.Contains("Connect a client", shown);
        Assert.DoesNotContain(note, installed);
        Assert.Contains("Connect a client", installed);
    });

    /// <summary>The Clients page as the app composes it (the view model from DI), without remote access.</summary>
    private List<string> RenderedTexts(AppPaths? paths)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IClientConfigLocations>(_locations);
        services.AddSingleton<IClipboardService>(_clipboard);
        services.AddSingleton<IConfirmationPrompt>(new FakeConfirm());
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IHttpTransportSettings>(new HttpOff());
        services.AddSingleton<IClientTokenStore>(new FakeTokenStore());
        services.AddSingleton(new HttpTransportStatus());
        services.AddTransient<ClientsViewModel>();
        if (paths is not null)
        {
            services.AddSingleton(paths);
        }

        using var provider = services.BuildServiceProvider();
        return [.. PageRendering.Texts(PageRendering.Layout(ClientsFeature.CreateClientsView(provider)))];
    }

    private sealed class HttpOff : IHttpTransportSettings
    {
        public HttpTransportOptions Current { get; } = new();

        public string? Problem => null;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private ClientSetupViewModel Card(string client) =>
        new ClientsViewModel(_locations, _clipboard, _time).Clients.Single(c => c.Name == client);

    /// <summary>Writes the client's file as an older or other copy would have, with other content to keep.</summary>
    private string WriteConfig(string client, string bridgePath)
    {
        var definition = client switch
        {
            ClaudeCode => ClientsViewModel.ClaudeCode(_locations),
            ClaudeDesktop => ClientsViewModel.ClaudeDesktop(_locations),
            _ => ClientsViewModel.Copilot(_locations),
        };
        var entry = (JsonObject)definition.Entry.DeepClone();
        entry["command"] = bridgePath;
        var root = new JsonObject
        {
            ["numStartups"] = 7,
            ["mcpServers"] = new JsonObject
            {
                ["other"] = new JsonObject { ["command"] = "npx", ["args"] = new JsonArray("-y", "some-server") },
                ["local-mcp"] = entry,
            },
        };
        Directory.CreateDirectory(Path.GetDirectoryName(definition.ConfigPath)!);
        File.WriteAllText(definition.ConfigPath, root.ToJsonString());
        return definition.ConfigPath;
    }

    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
    }
}
