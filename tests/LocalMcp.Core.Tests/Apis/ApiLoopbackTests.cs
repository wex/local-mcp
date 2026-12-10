using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>A raw HTTP/1.1 server on 127.0.0.1: one request per connection, answered by a script.</summary>
internal sealed class LoopbackServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<string> _requests = new();

    public LoopbackServer(Func<string, Stream, CancellationToken, Task> handle)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(() => AcceptAsync(handle));
    }

    public int Port { get; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>Each request's request line and headers, as received.</summary>
    public IReadOnlyList<string> Requests => _requests.ToArray();

    public static Task WriteAsync(Stream stream, string text, CancellationToken token) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(text), token).AsTask();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync(Func<string, Stream, CancellationToken, Task> handle)
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var head = await ReadHeadAsync(stream, _stop.Token);
                        _requests.Enqueue(head);
                        await handle(head, stream, _stop.Token);
                        await stream.FlushAsync(_stop.Token);
                    }
                    catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                    {
                        // The client went away (as it should for an oversize body).
                    }
                }
            });
        }
    }

    private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken token)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 65536)
        {
            if (await stream.ReadAsync(one, token) == 0)
            {
                break;
            }

            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
            {
                break;
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }
}

/// <summary>End-to-end checks against a real socket: redirects, an oversize chunked body, cookies, network failures.</summary>
public sealed class ApiLoopbackTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private static ApiClient NewClient() => new(new InMemorySecretStore(), TimeProvider.System, ApiHttp.CreateHandler());

    private static ApiSource Source(string baseUrl) =>
        new() { Name = "local", Kind = ApiKind.Rest, BaseUrl = baseUrl, RequestsPerMinute = 6000 };

    private static string Json(string body, string extra = "") =>
        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{extra}Connection: close\r\n\r\n{body}";

    private static string PathOf(string head) => head.Split(' ')[1];

    [Fact]
    public async Task Redirects_are_followed_on_the_same_origin_only()
    {
        LoopbackServer? server = null;
        server = new LoopbackServer((head, stream, token) => LoopbackServer.WriteAsync(stream, PathOf(head) switch
        {
            "/api/a" => "HTTP/1.1 302 Found\r\nLocation: /api/b\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            "/api/b" => Json("{\"at\":\"b\"}"),
            "/api/foreign" => $"HTTP/1.1 302 Found\r\nLocation: http://localhost:{server!.Port}/api/b\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            _ => "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
        }, token));
        await using var _ = server;
        using var client = NewClient();
        var source = Source(server.BaseUrl + "/api");

        var followed = await client.SendAsync(source, new ApiRequest("GET", "a"), ApiKit.Options(), Ct);
        Assert.Equal(200, followed.Status);
        Assert.Equal("b", (string?)followed.Json!["at"]);

        var foreign = await client.SendAsync(source, new ApiRequest("GET", "foreign"), ApiKit.Options(), Ct);
        Assert.Equal(302, foreign.Status);
        Assert.Contains(foreign.Headers, h => h.Key == "Location" && h.Value.StartsWith("http://localhost:", StringComparison.Ordinal));
        Assert.Equal(["/api/a", "/api/b", "/api/foreign"], server.Requests.Select(PathOf));
    }

    [Fact]
    public async Task An_endless_chunked_body_is_cut_at_the_cap_without_reading_it_all()
    {
        var chunk = new string('x', 8192);
        await using var server = new LoopbackServer(async (_, stream, token) =>
        {
            await LoopbackServer.WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n", token);
            for (var i = 0; i < 100_000 && !token.IsCancellationRequested; i++)
            {
                await LoopbackServer.WriteAsync(stream, $"2000\r\n{chunk}\r\n", token);
            }
        });
        using var client = NewClient();

        var result = await client.SendAsync(Source(server.BaseUrl), new ApiRequest("GET", "big"), ApiKit.Options(maxBytes: 1000, seconds: 20), Ct);

        Assert.True(result.Truncated);
        Assert.Equal(1001, result.Bytes);
        Assert.Equal(new string('x', 1000), result.Text);
    }

    [Fact]
    public async Task The_wire_request_has_our_headers_and_no_cookies()
    {
        await using var server = new LoopbackServer((_, stream, token) =>
            LoopbackServer.WriteAsync(stream, Json("{}", "Set-Cookie: session=abc; Path=/\r\n"), token));
        using var client = NewClient();
        var source = Source(server.BaseUrl);

        await client.SendAsync(source, new ApiRequest("GET", "one"), ApiKit.Options(), Ct);
        await client.SendAsync(source, new ApiRequest("GET", "two"), ApiKit.Options(), Ct);

        var second = server.Requests[1];
        Assert.Contains($"Host: 127.0.0.1:{server.Port}\r\n", second, StringComparison.Ordinal);
        Assert.Contains("User-Agent: local-mcp/", second, StringComparison.Ordinal);
        Assert.DoesNotContain("Cookie", second, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_refused_connection_fails_to_connect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var client = NewClient();

        var e = await Expect.FailsAsync(() => client.SendAsync(Source($"http://127.0.0.1:{port}"), new ApiRequest("GET", "x"), ApiKit.Options(), Ct), ErrorCode.ConnectionFailed);
        Assert.Contains($"127.0.0.1:{port}", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_fails_to_connect()
    {
        using var client = NewClient();
        var e = await Expect.FailsAsync(() => client.SendAsync(Source("https://no-such-host.invalid/api"), new ApiRequest("GET", "x"), ApiKit.Options(), Ct), ErrorCode.ConnectionFailed);
        Assert.Contains("no-such-host.invalid", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_tls_handshake_fails_to_connect()
    {
        // A plain-text server where https is expected: it answers the TLS hello with HTTP and hangs up.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(Ct);
            var stream = socket.GetStream();
            await LoopbackServer.WriteAsync(stream, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", Ct);
        }, Ct);
        try
        {
            using var client = NewClient();
            var e = await Expect.FailsAsync(() => client.SendAsync(Source($"https://127.0.0.1:{port}"), new ApiRequest("GET", "x"), ApiKit.Options(), Ct), ErrorCode.ConnectionFailed);
            Assert.Contains("secure connection", e.Message, StringComparison.Ordinal);
            await serve;
        }
        finally
        {
            listener.Stop();
        }
    }
}
