using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Server.Transport;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.Server.Tests;

/// <summary>
/// The real pipe listener and tools, wired to the shared fakes, on a unique pipe name.
/// Clients connect through the pipe with the bridge handshake, like the bridge does.
/// </summary>
internal sealed class TestServer : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly List<IAsyncDisposable> _clients = [];

    private TestServer(InMemoryProfileStore profiles, Action<IServiceCollection>? configure, Action<IServiceCollection>? afterModules = null)
    {
        Profiles = profiles;

        // configure runs first and the defaults below use TryAdd, so a test can replace any of them.
        var services = new ServiceCollection();
        configure?.Invoke(services);
        services.AddLogging();
        services.TryAddSingleton<TimeProvider>(Time);
        services.TryAddSingleton<IQueryRunner>(Runner);
        services.TryAddSingleton<IProfileStore>(Profiles);
        services.TryAddSingleton<IActivityLog>(Activity);
        services.TryAddSingleton<IApprovalService>(Approvals);
        services.TryAddSingleton<IPauseState>(Pause);
        services.TryAddSingleton<ISqlPreparer, LocalMcp.Core.Sql.SqlPreparer>();
        services.TryAddSingleton<LocalMcp.Core.Activity.ActivityRetention>();

        // Wave 2 services, so their tools bind; tests replace them through 'configure'.
        services.TryAddSingleton<IWorkspaceManager>(Workspaces);
        services.TryAddSingleton<IWorkspaceLoader>(Loader);
        services.TryAddSingleton<ISharedFolders>(Folders);
        services.TryAddSingleton<IScriptRunner>(Scripts);
        services.TryAddSingleton<IScriptLibrary>(Library);
        services.TryAddSingleton(new PipeServerOptions { PipeName = $"local-mcp-test-{Guid.NewGuid():N}" });

        // Wave 9 API sources: an empty store and the scripted client; API tests use the real Core client (RealApis).
        services.TryAddSingleton<IApiSourceStore>(Apis);
        services.TryAddSingleton<IApiClient>(ApiClient);
        services.TryAddSingleton<ISecretStore>(Secrets);
        services.TryAddSingleton<IApiWorkspaceLoader>(sp => Tools.Apis.RealApis.Loader(sp.GetRequiredService<IApiClient>()));
        services.AddServiceModules(typeof(ServerAssembly).Assembly);

        // For tests that need a module's registration gone (e.g. no OAuth extension).
        afterModules?.Invoke(services);
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        PipeName = _provider.GetRequiredService<PipeServerOptions>().PipeName;
        Listener = _provider.GetRequiredService<PipeListener>();
    }

    public string PipeName { get; }

    public FakeQueryRunner Runner { get; } = new();

    public InMemoryProfileStore Profiles { get; }

    public RecordingActivityLog Activity { get; } = new();

    public ScriptedApprovalService Approvals { get; } = new();

    public FakeWorkspaceManager Workspaces { get; } = new();

    public FakeWorkspaceLoader Loader { get; } = new();

    public InMemorySharedFolders Folders { get; } = new();

    public FakeScriptRunner Scripts { get; } = new();

    public InMemoryScriptLibrary Library { get; } = new();

    public InMemoryApiSourceStore Apis { get; } = new();

    public FakeApiClient ApiClient { get; } = new();

    public InMemorySecretStore Secrets { get; } = new();

    public PauseState Pause { get; } = new();

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    public IServiceProvider Services => _provider;

    internal PipeListener Listener { get; }

    public static async Task<TestServer> StartAsync(Profile[]? profiles = null, Action<IServiceCollection>? configure = null, Action<IServiceCollection>? afterModules = null)
    {
        var server = new TestServer(new InMemoryProfileStore(profiles ?? [TestProfiles.Sqlite("local")]), configure, afterModules);
        await server.Listener.StartAsync(TestContext.Current.CancellationToken);
        return server;
    }

    /// <summary>Connects a pipe and completes the bridge handshake; returns the pipe ready for MCP traffic.</summary>
    public async Task<NamedPipeClientStream> ConnectPipeAsync(string label, CancellationToken ct)
    {
        var pipe = LocalMcp.Core.Contracts.BridgePipe.CreateClient(PipeName);
        _clients.Add(pipe);
        await pipe.ConnectAsync(ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(BridgeHandshake.FormatHello(label)), ct);
        var reply = await ReadLineAsync(pipe, ct);
        Assert.Equal(BridgeHandshake.Ok, reply);
        return pipe;
    }

    public async Task<McpClient> ConnectAsync(string label = "test-client", CancellationToken ct = default)
    {
        var pipe = await ConnectPipeAsync(label, ct);
        var transport = new StreamClientTransport(serverInput: pipe, serverOutput: pipe, NullLoggerFactory.Instance);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions { ClientInfo = new Implementation { Name = "test-mcp-client", Version = "1.0" } },
            cancellationToken: ct);
        _clients.Add(client);
        return client;
    }

    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < BridgeHandshake.MaxLineBytes)
        {
            if (await stream.ReadAsync(one, ct) == 0)
            {
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
            }

            if (one[0] == (byte)'\n')
            {
                break;
            }

            bytes.Add(one[0]);
        }

        return Encoding.UTF8.GetString([.. bytes]).TrimEnd('\r');
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _clients.Count - 1; i >= 0; i--)
        {
            try
            {
                await _clients[i].DisposeAsync();
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        await Listener.DisposeAsync();
        await _provider.DisposeAsync();
        Pause.Dispose();
    }
}

/// <summary>Helpers for reading tool results.</summary>
internal static class ToolResultAssert
{
    public static JsonElement Structured(CallToolResult result)
    {
        Assert.NotNull(result.StructuredContent);
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    /// <summary>Asserts a successful result and returns its structured content.</summary>
    public static JsonElement Success(CallToolResult result)
    {
        var json = Structured(result);
        Assert.True(result.IsError != true, $"Expected success, got {json}");
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal(json.GetRawText(), JsonDocument.Parse(text.Text).RootElement.GetRawText());
        return json;
    }

    /// <summary>Asserts an error result in the SPEC 6 shape with the given wire code; returns the message.</summary>
    public static string Error(CallToolResult result, string code)
    {
        Assert.True(result.IsError, "Expected an error result.");
        var json = Structured(result);
        var error = json.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString();
        Assert.False(string.IsNullOrWhiteSpace(message));
        return message!;
    }

    public static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) =>
        args.ToDictionary(a => a.Name, a => a.Value);

    /// <summary>Polls <paramref name="condition"/> until it holds; fails after 10 seconds.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not reached within 10 seconds.");
            await Task.Delay(10, ct);
        }
    }
}
