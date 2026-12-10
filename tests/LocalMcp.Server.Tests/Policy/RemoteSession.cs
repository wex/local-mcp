using System.IO.Pipes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>
/// A remote (cloud) session on a <see cref="TestServer"/>, built through the session runner's
/// public seams the way the remote listener uses them (<see cref="McpSessionRunner.OpenSession"/>,
/// <see cref="McpSessionRunner.ConfigureServerOptions"/>, <see cref="McpSessionRunner.ServeAsync"/>),
/// over an in-process named pipe instead of HTTP. Dispose it before the server.
/// </summary>
internal sealed class RemoteSession : IAsyncDisposable
{
    private readonly SessionScope _scope;
    private readonly NamedPipeServerStream _serverPipe;
    private readonly NamedPipeClientStream _clientPipe;
    private readonly StreamServerTransport _transport;
    private readonly McpServer _server;
    private readonly CancellationTokenSource _stop;
    private readonly Task _serving;

    private RemoteSession(
        SessionScope scope,
        NamedPipeServerStream serverPipe,
        NamedPipeClientStream clientPipe,
        StreamServerTransport transport,
        McpServer server,
        CancellationTokenSource stop,
        Task serving,
        McpClient client)
    {
        _scope = scope;
        _serverPipe = serverPipe;
        _clientPipe = clientPipe;
        _transport = transport;
        _server = server;
        _stop = stop;
        _serving = serving;
        Client = client;
    }

    public McpClient Client { get; }

    public ClientSession Session => _scope.Session;

    public static async Task<RemoteSession> ConnectAsync(TestServer server, Guid principalId, string label, CancellationToken ct) =>
        await ConnectAsync(server, new SessionIdentity(label, ClientOrigin.Remote, principalId), ct);

    public static async Task<RemoteSession> ConnectAsync(TestServer server, SessionIdentity identity, CancellationToken ct)
    {
        var runner = server.Services.GetRequiredService<McpSessionRunner>();
        var loggers = server.Services.GetRequiredService<ILoggerFactory>();

        var name = $"local-mcp-remote-test-{Guid.NewGuid():N}";
        var serverPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var clientPipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var accepted = serverPipe.WaitForConnectionAsync(ct);
        await clientPipe.ConnectAsync(ct);
        await accepted;

        var scope = runner.OpenSession(identity);
        var options = new McpServerOptions();
        runner.ConfigureServerOptions(options, identity);
        var transport = new StreamServerTransport(serverPipe, serverPipe, WellKnownNames.ServerName, loggers);
        var mcpServer = McpServer.Create(transport, options, loggers, scope.Services);
        var stop = new CancellationTokenSource();
        var serving = runner.ServeAsync(scope, mcpServer, stop.Token);

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(serverInput: clientPipe, serverOutput: clientPipe, loggers),
            new McpClientOptions { ClientInfo = new Implementation { Name = "cloud-mcp-client", Version = "1.0" } },
            cancellationToken: ct);
        return new RemoteSession(scope, serverPipe, clientPipe, transport, mcpServer, stop, serving, client);
    }

    public async Task<IReadOnlyList<string>> ToolNamesAsync(CancellationToken ct) =>
        (await Client.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).Order(StringComparer.Ordinal).ToList();

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _stop.CancelAsync();
        try
        {
            await _serving;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }

        await _server.DisposeAsync();
        await _transport.DisposeAsync();
        await _scope.DisposeAsync();
        await _clientPipe.DisposeAsync();
        await _serverPipe.DisposeAsync();
        _stop.Dispose();
    }
}

/// <summary>A <see cref="TestServer"/> with a client policy store, and helpers to connect local and remote sessions.</summary>
internal sealed class PolicyHarness : IAsyncDisposable
{
    private readonly List<RemoteSession> _remotes = [];

    private PolicyHarness(TestServer server, InMemoryClientPolicyStore policies)
    {
        Server = server;
        Policies = policies;
    }

    public static Guid Principal { get; } = Guid.Parse("5b5b5b5b-0000-4000-8000-000000000001");

    public TestServer Server { get; }

    public InMemoryClientPolicyStore Policies { get; }

    public static async Task<PolicyHarness> StartAsync(Profile[]? profiles = null, Action<IServiceCollection>? configure = null)
    {
        var policies = new InMemoryClientPolicyStore();
        var server = await TestServer.StartAsync(
            profiles ?? [TestProfiles.Sqlite("sales"), TestProfiles.Sqlite("payroll")],
            services =>
            {
                services.AddSingleton<IClientPolicyStore>(policies);
                configure?.Invoke(services);
            });
        return new PolicyHarness(server, policies);
    }

    public Task SetPolicyAsync(ClientPolicy policy) => Policies.SaveAsync(Principal, policy, TestContext.Current.CancellationToken);

    public Task<McpClient> LocalAsync(CancellationToken ct) => Server.ConnectAsync("local-agent", ct);

    public async Task<RemoteSession> RemoteAsync(CancellationToken ct)
    {
        var remote = await RemoteSession.ConnectAsync(Server, Principal, "cloud-agent", ct);
        _remotes.Add(remote);
        return remote;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var remote in _remotes)
        {
            await remote.DisposeAsync();
        }

        await Server.DisposeAsync();
    }
}
