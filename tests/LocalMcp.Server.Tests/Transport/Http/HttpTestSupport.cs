using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LocalMcp.Server.Tests.Transport.Http;

/// <summary>Settings held in memory; <see cref="SaveAsync"/> raises <see cref="Changed"/> like the JSON store.</summary>
internal sealed class InMemoryHttpSettings : IHttpTransportSettings
{
    public HttpTransportOptions Current { get; private set; } = new();

    public string? Problem => null;

    public event EventHandler? Changed;

    public Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default)
    {
        Current = options;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

/// <summary>Client tokens in memory, with the same contract as the DPAPI store (minus the file).</summary>
internal sealed class InMemoryTokenStore : IClientTokenStore
{
    private readonly ConcurrentDictionary<string, ClientToken> _tokens = new(StringComparer.Ordinal);

    public event EventHandler? Changed;

    public int VerifyCalls { get; private set; }

    public Task<IReadOnlyList<ClientToken>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ClientToken>>(_tokens.Values.OrderBy(t => t.CreatedAt).ToList());

    public Task<NewClientToken> CreateAsync(string label, CancellationToken cancellationToken = default) =>
        CreateAsync(label, ClientTokenKind.Local, cancellationToken);

    public Task<NewClientToken> CreateAsync(string label, ClientTokenKind kind, CancellationToken cancellationToken = default)
    {
        var token = new ClientToken(Guid.NewGuid(), label, DateTimeOffset.UnixEpoch, null, kind);
        var value = "lmcp_test_" + Guid.NewGuid().ToString("N");
        _tokens[value] = token;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(new NewClientToken(token, value));
    }

    public Task RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        foreach (var (value, token) in _tokens)
        {
            if (token.Id == id)
            {
                _tokens.TryRemove(value, out _);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public Task<ClientToken?> VerifyAsync(string presented, CancellationToken cancellationToken = default)
    {
        VerifyCalls++;
        return Task.FromResult(_tokens.TryGetValue(presented, out var token) ? token : null);
    }
}

/// <summary>Records ended sessions.</summary>
internal sealed class RecordingSessionObserver : ISessionObserver
{
    private readonly ConcurrentQueue<string> _ended = new();

    public IReadOnlyList<string> Ended => _ended.ToArray();

    public ValueTask SessionEndedAsync(string sessionId)
    {
        _ended.Enqueue(sessionId);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="TestServer"/> (the pipe listener and real tools on the shared fakes) plus the
/// HTTP transport host on a free loopback port, with settings and tokens in memory.
/// </summary>
internal sealed class HttpTestServer : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _clients = [];

    private HttpTestServer(TestServer server, InMemoryHttpSettings settings, InMemoryTokenStore tokens, RecordingSessionObserver observer)
    {
        Server = server;
        Settings = settings;
        Tokens = tokens;
        Observer = observer;
        Host = server.Services.GetRequiredService<HttpTransportHost>();
        Status = server.Services.GetRequiredService<HttpTransportStatus>();
    }

    public TestServer Server { get; }

    public InMemoryHttpSettings Settings { get; }

    public InMemoryTokenStore Tokens { get; }

    public RecordingSessionObserver Observer { get; }

    public HttpTransportStatus Status { get; }

    internal HttpTransportHost Host { get; }

    public int Port => Settings.Current.Port;

    public Uri Endpoint => new($"http://127.0.0.1:{Port}{HttpTransportOptions.EndpointPath}");

    /// <summary>
    /// Starts the server; with <paramref name="enabled"/> HTTP is turned on at a free port before
    /// the host starts, and the call returns once the listener is bound there (on another free
    /// port if that one was taken in the meantime, see <see cref="LoopbackPorts"/>).
    /// </summary>
    public static async Task<HttpTestServer> StartAsync(bool enabled = true, Profile[]? profiles = null, TimeSpan? idleTimeout = null)
    {
        var settings = new InMemoryHttpSettings();
        var tokens = new InMemoryTokenStore();
        var observer = new RecordingSessionObserver();
        if (enabled)
        {
            await settings.SaveAsync(new HttpTransportOptions
            {
                Enabled = true,
                Port = FreePort(),
                IdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30),
            });
        }

        var server = await TestServer.StartAsync(profiles, services =>
        {
            services.AddSingleton<IHttpTransportSettings>(settings);
            services.AddSingleton<IClientTokenStore>(tokens);
            services.AddSingleton<ISessionObserver>(observer);
        });
        var http = new HttpTestServer(server, settings, tokens, observer);
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await http.Host.StartAsync(ct);
            if (enabled && !http.ListensOn(http.Port))
            {
                await http.ListenOnFreePortAsync(ct);
            }
        }
        catch
        {
            await http.DisposeAsync();
            throw;
        }

        return http;
    }

    /// <summary>
    /// A port free on both loopback addresses right now. Only a guess: the probe is closed
    /// before the listener binds, so start listeners through <see cref="LoopbackPorts.BindAsync"/>.
    /// </summary>
    public static int FreePort()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var v4 = new TcpListener(IPAddress.Loopback, 0);
            v4.Start();
            var port = ((IPEndPoint)v4.LocalEndpoint).Port;
            try
            {
                if (!Socket.OSSupportsIPv6)
                {
                    return port;
                }

                var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                try
                {
                    v6.Start();
                    return port;
                }
                catch (SocketException)
                {
                    continue;
                }
                finally
                {
                    v6.Stop();
                }
            }
            finally
            {
                v4.Stop();
            }
        }

        throw new InvalidOperationException("No free port found.");
    }

    /// <summary>
    /// Turns HTTP on at a free port through the settings, as the Clients page does, and waits
    /// until the listener is bound there; tries another port while the chosen one was taken.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <param name="pickPort">Where the ports come from (<see cref="FreePort"/> by default).</param>
    /// <returns>The port it listens on.</returns>
    public Task<int> ListenOnFreePortAsync(CancellationToken ct, Func<int>? pickPort = null) =>
        LoopbackPorts.BindAsync(
            async port =>
            {
                await Settings.SaveAsync(Settings.Current with { Enabled = true, Port = port }, ct);
                await ToolResultAssert.WaitUntilAsync(() => ListensOn(port) || FailedOn(port), ct);
                return ListensOn(port);
            },
            () => Status.Message,
            pickPort);

    private bool ListensOn(int port) => Status.State == HttpTransportState.Listening && Host.ListeningPort == port;

    private bool FailedOn(int port) =>
        Status.State == HttpTransportState.Failed
        && Status.Message.Contains(FormattableString.Invariant($"port {port}:"), StringComparison.Ordinal);

    public async Task<string> CreateTokenAsync(string label)
    {
        var created = await Tokens.CreateAsync(label, TestContext.Current.CancellationToken);
        return created.Value;
    }

    /// <param name="token">Bearer token, or null to send none.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="endpoint">Defaults to the IPv4 endpoint.</param>
    /// <param name="getStream">Whether the client keeps the standalone GET stream open (which keeps a session from going idle).</param>
    public async Task<McpClient> ConnectAsync(string? token, CancellationToken ct, Uri? endpoint = null, bool getStream = true)
    {
        var headers = new Dictionary<string, string>();
        if (token is not null)
        {
            headers["Authorization"] = $"Bearer {token}";
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = endpoint ?? Endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = headers,
                EnableStandaloneGetStream = getStream,
            },
            NullLoggerFactory.Instance);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions { ClientInfo = new Implementation { Name = "test-http-client", Version = "1.0" } },
            cancellationToken: ct);
        _clients.Add(client);
        return client;
    }

    /// <summary>A raw JSON-RPC <c>initialize</c> POST, for the request checks.</summary>
    public static HttpRequestMessage InitializeRequest(Uri endpoint, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _clients.Count - 1; i >= 0; i--)
        {
            try
            {
                await _clients[i].DisposeAsync();
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        await Host.StopAsync(CancellationToken.None);
        await Server.DisposeAsync();
    }
}
