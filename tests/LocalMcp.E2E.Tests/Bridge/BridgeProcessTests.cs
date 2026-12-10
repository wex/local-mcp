using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Transport;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.E2E.Tests.Bridge;

/// <summary>
/// Runs the built bridge executable as a process, the way an MCP client does, against the
/// real pipe listener wired to fakes (or a fake pipe server). The bridge's environment points
/// it at a test pipe and at an app path that does not exist, so the real app is never started.
/// </summary>
public sealed class BridgeProcessTests
{
    private static readonly string MissingApp = Path.Combine(Path.GetTempPath(), $"local-mcp-no-app-{Guid.NewGuid():N}", "LocalMcp.exe");

    [Fact]
    public async Task Initialize_and_tools_list_round_trip_through_the_bridge()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await FakeApp.StartAsync(ct);

        var stopwatch = Stopwatch.StartNew();
        using var bridge = StartBridge(app.PipeName, "e2e-bridge");
        var stderr = bridge.StandardError.ReadToEndAsync(ct);

        var transport = new StreamClientTransport(bridge.StandardInput.BaseStream, bridge.StandardOutput.BaseStream, NullLoggerFactory.Instance);
        var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var initialized = stopwatch.Elapsed;

        Assert.Equal(WellKnownNames.ServerName, client.ServerInfo?.Name);
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        Assert.Contains(tools, t => t.Name == "db_query");
        Assert.Contains(tools, t => t.Name == "list_profiles");

        var result = await client.CallToolAsync("list_profiles", cancellationToken: ct);
        Assert.NotEqual(true, result.IsError);
        var json = JsonSerializer.SerializeToElement(result.StructuredContent);
        Assert.Equal("e2e", json.GetProperty("profiles")[0].GetProperty("name").GetString());

        var entry = Assert.Single(app.Activity.Entries);
        Assert.Equal("e2e-bridge", entry.Client);
        Assert.Equal("list_profiles", entry.Tool);

        TestContext.Current.TestOutputHelper?.WriteLine($"Bridge process start to MCP initialize done: {initialized.TotalMilliseconds:0} ms");

        // The client going away (stdin closed) ends the bridge and the session.
        await client.DisposeAsync();
        bridge.StandardInput.Close();
        await bridge.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(0, bridge.ExitCode);
        Assert.Equal(string.Empty, await stderr);
        await WaitUntilAsync(() => app.Sessions.Current.Count == 0, ct);
    }

    [Fact]
    public async Task Refused_handshake_exits_non_zero_with_the_reason_on_stderr()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The bridge runs on Windows.");
        var ct = TestContext.Current.CancellationToken;
        var pipeName = $"local-mcp-e2e-{Guid.NewGuid():N}";
        string? hello = null;

#pragma warning disable CA1416 // Skipped off Windows above.
        await using var server = LocalMcp.Server.Transport.PipeAccess.CreateServer(pipeName, firstInstance: true);
#pragma warning restore CA1416
        var fakeApp = Task.Run(
            async () =>
            {
                await server.WaitForConnectionAsync(ct);
                hello = await ReadLineAsync(server, ct);
                await server.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatError("PAUSED", "local-mcp is paused.")), ct);
                await server.FlushAsync(ct);
            },
            ct);

        using var bridge = StartBridge(pipeName, "refused-client");
        var stdout = bridge.StandardOutput.ReadToEndAsync(ct);
        var stderr = bridge.StandardError.ReadToEndAsync(ct);
        await bridge.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await fakeApp;

        Assert.Equal("LOCALMCP/1 client=refused-client", hello);
        Assert.Equal(2, bridge.ExitCode);
        Assert.Equal(string.Empty, await stdout);
        var error = await stderr;
        Assert.Contains("refused", error, StringComparison.Ordinal);
        Assert.Contains("PAUSED local-mcp is paused.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_app_exits_non_zero_with_a_message_on_stderr()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bridge = StartBridge($"local-mcp-e2e-missing-{Guid.NewGuid():N}", "nobody");
        var stdout = bridge.StandardOutput.ReadToEndAsync(ct);
        var stderr = bridge.StandardError.ReadToEndAsync(ct);

        await bridge.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(3, bridge.ExitCode);
        Assert.Equal(string.Empty, await stdout);
        Assert.Contains("LocalMcp.exe was not found", await stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cold_start_is_measured()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await FakeApp.StartAsync(ct);

        var timings = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            using var bridge = StartBridge(app.PipeName, "timing");
            var transport = new StreamClientTransport(bridge.StandardInput.BaseStream, bridge.StandardOutput.BaseStream, NullLoggerFactory.Instance);
            await using (var client = await McpClient.CreateAsync(transport, cancellationToken: ct))
            {
                timings.Add(stopwatch.Elapsed.TotalMilliseconds);
            }

            bridge.StandardInput.Close();
            await bridge.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        var sorted = timings.Order().ToList();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Bridge start to MCP initialize done (ms): {string.Join(", ", timings.Select(t => t.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}; median {sorted[2]:0}");
        Assert.True(sorted[2] < 5000, $"Median bridge cold start {sorted[2]:0} ms");
    }

    private static Process StartBridge(string pipeName, string label)
    {
        Assert.True(File.Exists(BridgePaths.Executable), BridgePaths.Executable);
        var info = new ProcessStartInfo(BridgePaths.Executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(WellKnownNames.ClientArgument);
        info.ArgumentList.Add(label);
        info.Environment["LOCALMCP_PIPE"] = pipeName;
        info.Environment["LOCALMCP_APP"] = MissingApp;
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the bridge.");
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, ct) == 1 && one[0] != (byte)'\n')
        {
            bytes.Add(one[0]);
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not reached within 10 seconds.");
            await Task.Delay(10, ct);
        }
    }

    /// <summary>The app's pipe listener and tools, wired to the shared fakes.</summary>
    private sealed class FakeApp : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly PipeListener _listener;

        private FakeApp()
        {
            PipeName = $"local-mcp-e2e-{Guid.NewGuid():N}";
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IQueryRunner>(new FakeQueryRunner());
            services.AddSingleton<IProfileStore>(new InMemoryProfileStore(TestProfiles.Sqlite("e2e")));
            services.AddSingleton<IActivityLog>(Activity);
            services.AddSingleton<IApprovalService>(new ScriptedApprovalService());
            services.AddSingleton<IPauseState>(new PauseState());
            services.AddSingleton(new PipeServerOptions { PipeName = PipeName });
            services.AddServiceModules(typeof(ServerAssembly).Assembly);
            _provider = services.BuildServiceProvider();
            _listener = _provider.GetRequiredService<PipeListener>();
            Sessions = _provider.GetRequiredService<SessionRegistry>();
        }

        public string PipeName { get; }

        public RecordingActivityLog Activity { get; } = new();

        public SessionRegistry Sessions { get; }

        public static async Task<FakeApp> StartAsync(CancellationToken ct)
        {
            var app = new FakeApp();
            await app._listener.StartAsync(ct);
            return app;
        }

        public async ValueTask DisposeAsync()
        {
            await _listener.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}
