using System.Collections.Concurrent;
using System.Net.Http.Headers;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tests.Transport.Http;
using LocalMcp.Server.Transport.Remote;
using LocalMcp.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static System.FormattableString;

namespace LocalMcp.Server.Tests.Transport.Remote;

/// <summary>Which header a test client puts its credential in.</summary>
public enum CredentialHeader
{
    Bearer,
    ApiKey,
}

/// <summary>
/// A stand-in for the OAuth authorization server (WP 5C): access tokens map to OAuth clients of
/// an <see cref="InMemoryOAuthClientStore"/>, valid while the client is in the store and only
/// for <see cref="ExpectedResource"/>; maps <c>GET /oauth/ping</c>.
/// </summary>
internal sealed class FakeRemoteAuthExtension(InMemoryOAuthClientStore clients) : IRemoteAuthExtension
{
    private readonly ConcurrentDictionary<string, Guid> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Uri> _resources = new();

    public const string PingPath = "/oauth/ping";

    public Uri? ExpectedResource { get; set; }

    public IReadOnlyList<Uri> Resources => _resources.ToArray();

    public Uri Issuer(Uri publicBaseUrl) => new(publicBaseUrl, "/");

    public void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet(PingPath, () => Results.Text("pong"));

    /// <summary>Approves an OAuth client and returns an access token for it.</summary>
    public string Issue(Guid clientId, string label)
    {
        clients.Add(new OAuthClient(clientId, label, label, "chatgpt.com", DateTimeOffset.UnixEpoch, null));
        var token = "oauth_at_" + Guid.NewGuid().ToString("N");
        _tokens[token] = clientId;
        return token;
    }

    public async Task<RemotePrincipal?> ValidateAccessTokenAsync(string accessToken, Uri resource, CancellationToken cancellationToken)
    {
        _resources.Enqueue(resource);
        if (!_tokens.TryGetValue(accessToken, out var id) || (ExpectedResource is not null && resource != ExpectedResource))
        {
            return null;
        }

        var client = (await clients.ListAsync(cancellationToken)).FirstOrDefault(c => c.Id == id);
        return client is null ? null : new RemotePrincipal(client.Id, client.Label);
    }
}

/// <summary>Sets headers the MCP client cannot (Host) on every request it sends.</summary>
internal sealed class RewritingHandler(Action<HttpRequestMessage> edit) : DelegatingHandler(new SocketsHttpHandler())
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        edit(request);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// <see cref="TestServer"/> plus the remote listener on a free loopback port, with the public
/// URL <see cref="PublicBaseUrl"/>, the rewrite <c>localhost:&lt;port&gt;</c>, settings and
/// tokens in memory, and optionally the fake OAuth extension.
/// </summary>
internal sealed class RemoteTestServer : IAsyncDisposable
{
    public const string PublicHost = "tunnel.example.test";

    public const string PublicBaseUrl = "https://" + PublicHost;

    /// <summary>A protocol revision that still has the initialize handshake and MCP sessions.</summary>
    public const string LegacyProtocol = "2025-11-25";

    private readonly List<IAsyncDisposable> _clients = [];

    private RemoteTestServer(TestServer server, InMemoryRemoteAccessSettings settings, InMemoryTokenStore tokens, RecordingSessionObserver observer, FakeRemoteAuthExtension? extension, InMemoryOAuthClientStore oauthClients)
    {
        Server = server;
        Settings = settings;
        Tokens = tokens;
        Observer = observer;
        Extension = extension;
        OAuthClients = oauthClients;
        Host = server.Services.GetRequiredService<RemoteAccessHost>();
        Status = server.Services.GetRequiredService<RemoteAccessStatus>();
        Registry = server.Services.GetRequiredService<SessionRegistry>();
    }

    public TestServer Server { get; }

    public InMemoryRemoteAccessSettings Settings { get; }

    public InMemoryTokenStore Tokens { get; }

    public RecordingSessionObserver Observer { get; }

    public FakeRemoteAuthExtension? Extension { get; }

    public InMemoryOAuthClientStore OAuthClients { get; }

    public RemoteAccessStatus Status { get; }

    public SessionRegistry Registry { get; }

    internal RemoteAccessHost Host { get; }

    public int Port => Settings.Current.Port;

    /// <summary>The loopback endpoint the tunnel would forward to.</summary>
    public Uri Endpoint => new($"http://127.0.0.1:{Port}{HttpTransportOptions.EndpointPath}");

    public string Rewrite => $"localhost:{Port}";

    public IReadOnlyList<ClientSession> RemoteSessions => Registry.Current.Where(s => s.Origin == ClientOrigin.Remote).ToList();

    public static async Task<RemoteTestServer> StartAsync(bool enabled = true, bool withExtension = false, Profile[]? profiles = null, TimeSpan? idleTimeout = null)
    {
        var settings = new InMemoryRemoteAccessSettings();
        var tokens = new InMemoryTokenStore();
        var observer = new RecordingSessionObserver();
        var oauthClients = new InMemoryOAuthClientStore();
        var extension = withExtension ? new FakeRemoteAuthExtension(oauthClients) : null;
        var port = HttpTestServer.FreePort();
        var options = new RemoteAccessOptions
        {
            Enabled = enabled,
            Port = port,
            PublicBaseUrl = PublicBaseUrl,
            AllowedHostRewrites = [$"localhost:{port}"],
            IdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30),
        };
        await settings.SaveAsync(options);

        var server = await TestServer.StartAsync(profiles, services =>
        {
            services.AddSingleton<IRemoteAccessSettings>(settings);
            services.AddSingleton<IClientTokenStore>(tokens);
            services.AddSingleton<ISessionObserver>(observer);
            services.AddSingleton<IOAuthClientStore>(oauthClients);

            // These tests are about the listener, not the client policy (WP 5B has its own):
            // every remote client may use every profile.
            services.AddSingleton<IClientPolicyStore>(new AllowEverythingPolicies((profiles ?? [TestProfiles.Sqlite("local")]).Select(p => p.Name).ToList()));
            if (extension is not null)
            {
                services.AddSingleton<IRemoteAuthExtension>(extension);
            }
        },
        afterModules: services =>
        {
            // Without a fake extension these tests run with none at all, not with the built-in
            // authorization server (WP 5C) that the server assembly registers.
            if (extension is null)
            {
                services.RemoveAll<IRemoteAuthExtension>();
            }
        });
        var remote = new RemoteTestServer(server, settings, tokens, observer, extension, oauthClients);
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await remote.Host.StartAsync(ct);
            if (enabled && !ListensOn(remote.Host, remote.Status, port))
            {
                await remote.ListenOnFreePortAsync(ct);
            }
        }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }

        return remote;
    }

    /// <summary>
    /// Turns remote access on through the settings and waits until the listener is bound; on
    /// another free port if its port was taken while it was off (see <see cref="LoopbackPorts"/>).
    /// </summary>
    /// <returns>The port it listens on.</returns>
    public async Task<int> EnableAsync(CancellationToken ct)
    {
        var port = Port;
        await Settings.SaveAsync(Settings.Current with { Enabled = true }, ct);
        return await ListensOnAsync(Host, Status, port, ct) ? port : await ListenOnFreePortAsync(ct);
    }

    /// <inheritdoc cref="ListenOnFreePortAsync(InMemoryRemoteAccessSettings, RemoteAccessHost, RemoteAccessStatus, CancellationToken, Func{int})"/>
    public Task<int> ListenOnFreePortAsync(CancellationToken ct, Func<int>? pickPort = null) => ListenOnFreePortAsync(Settings, Host, Status, ct, pickPort);

    /// <summary>
    /// Turns remote access on at a free port through the settings and waits until the listener
    /// is bound there; tries another port while the chosen one was taken (see
    /// <see cref="LoopbackPorts"/>). A rewrite <c>localhost:&lt;port&gt;</c> follows the port.
    /// </summary>
    /// <param name="settings">The listener's settings.</param>
    /// <param name="host">The listener.</param>
    /// <param name="status">The listener's status.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="pickPort">Where the ports come from (<see cref="HttpTestServer.FreePort"/> by default).</param>
    /// <returns>The port it listens on.</returns>
    public static Task<int> ListenOnFreePortAsync(InMemoryRemoteAccessSettings settings, RemoteAccessHost host, RemoteAccessStatus status, CancellationToken ct, Func<int>? pickPort = null) =>
        LoopbackPorts.BindAsync(
            async port =>
            {
                var current = settings.Current;
                var oldRewrite = Invariant($"localhost:{current.Port}");
                await settings.SaveAsync(
                    current with
                    {
                        Enabled = true,
                        Port = port,
                        AllowedHostRewrites = current.AllowedHostRewrites.Select(r => r == oldRewrite ? Invariant($"localhost:{port}") : r).ToList(),
                    },
                    ct);
                return await ListensOnAsync(host, status, port, ct);
            },
            () => status.Message,
            pickPort);

    /// <summary>Waits until the listener has tried <paramref name="port"/>; true when it is bound there.</summary>
    private static async Task<bool> ListensOnAsync(RemoteAccessHost host, RemoteAccessStatus status, int port, CancellationToken ct)
    {
        await ToolResultAssert.WaitUntilAsync(
            () => ListensOn(host, status, port)
                || (status.State == RemoteAccessState.Failed && status.Message.Contains(Invariant($"port {port}:"), StringComparison.Ordinal)),
            ct);
        return ListensOn(host, status, port);
    }

    private static bool ListensOn(RemoteAccessHost host, RemoteAccessStatus status, int port) =>
        status.State == RemoteAccessState.Listening && host.ListeningPort == port;

    public async Task<NewClientToken> CreateTokenAsync(string label, ClientTokenKind kind = ClientTokenKind.Remote) =>
        await Tokens.CreateAsync(label, kind, TestContext.Current.CancellationToken);

    /// <summary>An HTTP client that sends <paramref name="host"/> (default: the public host) as Host, as a tunnel would.</summary>
    public static HttpClient RawClient(string? host = PublicHost) =>
        new(new RewritingHandler(r =>
        {
            if (host is not null)
            {
                r.Headers.Host = host;
            }
        }));

    /// <summary>A raw <c>initialize</c> POST to the remote endpoint with the credential in <paramref name="header"/>.</summary>
    public HttpRequestMessage InitializeRequest(string? credential, CredentialHeader header = CredentialHeader.Bearer, string? path = null)
    {
        var request = HttpTestServer.InitializeRequest(path is null ? Endpoint : new Uri(Endpoint, path), null);
        if (credential is not null)
        {
            if (header == CredentialHeader.Bearer)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            }
            else
            {
                request.Headers.TryAddWithoutValidation("X-Api-Key", credential);
            }
        }

        return request;
    }

    /// <summary>
    /// Connects the SDK's MCP client through the remote listener, as a cloud client behind a
    /// tunnel would. <paramref name="protocolVersion"/> null means the SDK's default, the
    /// sessionless 2026-07-28 revision; <see cref="LegacyProtocol"/> uses the initialize handshake.
    /// </summary>
    public async Task<McpClient> ConnectAsync(
        string credential,
        CancellationToken ct,
        CredentialHeader header = CredentialHeader.Bearer,
        string? protocolVersion = LegacyProtocol,
        string host = PublicHost,
        bool getStream = true,
        string clientName = "test-cloud-client")
    {
        var headers = new Dictionary<string, string>();
        if (header == CredentialHeader.Bearer)
        {
            headers["Authorization"] = $"Bearer {credential}";
        }
        else
        {
            headers["X-Api-Key"] = credential;
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = Endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = headers,
                EnableStandaloneGetStream = getStream,
            },
            RawClient(host),
            NullLoggerFactory.Instance,
            ownsHttpClient: true);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = clientName, Version = "1.0" },
                ProtocolVersion = protocolVersion,
            },
            cancellationToken: ct);
        _clients.Add(client);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _clients.Count - 1; i >= 0; i--)
        {
            try
            {
                await _clients[i].DisposeAsync();
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException or OperationCanceledException or McpException)
            {
            }
        }

        await Host.StopAsync(CancellationToken.None);
        await Server.DisposeAsync();
    }
}

/// <summary>A policy store that lets every remote client use the given profiles and read shared folders.</summary>
internal sealed class AllowEverythingPolicies(IReadOnlyList<string> profiles) : IClientPolicyStore
{
    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public string? Problem => null;

    public ClientPolicy Get(Guid principalId) => new() { AllowedProfiles = profiles, ReadSharedFolders = true, Timeout = null };

    public Task SaveAsync(Guid principalId, ClientPolicy policy, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task RemoveAsync(Guid principalId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
