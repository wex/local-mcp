using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Transport.Http;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Transport.Http;

/// <summary>
/// The Streamable HTTP transport end to end: a real MCP client over HTTP against the real
/// tools on the shared fakes, and raw requests for the refusals (SPEC 4.1).
/// </summary>
public sealed class HttpTransportTests
{
    private static QueryResult OneRow() => new([new ColumnInfo("id", "INT8")], [new JsonObject { ["id"] = 1 }], 1, false, 3);

    [Fact]
    public async Task A_client_with_a_token_initializes_lists_tools_queries_and_gets_an_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync(profiles: [TestProfiles.Sqlite("main", writeMode: WriteMode.Ask)]);
        http.Server.Runner.OnQuery = (_, _) => Task.FromResult(OneRow());
        http.Server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(1, 2));
        http.Server.Approvals.Decision = ApprovalDecision.Allow;
        var token = await http.CreateTokenAsync("vscode");

        var client = await http.ConnectAsync(token, ct);

        Assert.Equal(WellKnownNames.ServerName, client.ServerInfo?.Name);
        Assert.Contains("list_profiles first", client.ServerInstructions, StringComparison.Ordinal);
        var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).ToList();
        Assert.Contains("db_query", tools);
        Assert.Contains("db_exec", tools);

        var rows = Success(await client.CallToolAsync("db_query", Args(("profile", "main"), ("sql", "select 1")), cancellationToken: ct));
        Assert.Equal(1, rows.GetProperty("row_count").GetInt32());

        Success(await client.CallToolAsync("db_exec", Args(("profile", "main"), ("sql", "delete from t where id = ?"), ("params", new object[] { 1 })), cancellationToken: ct));
        var approval = Assert.Single(http.Server.Approvals.Requests);
        Assert.Equal("vscode", approval.Client);

        // Both calls ran in one session, labelled with the token's label.
        var entries = http.Server.Activity.Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal("vscode", e.Client));
        Assert.Single(entries.Select(e => e.SessionId).Distinct());
        Assert.Equal(approval.SessionId, entries[0].SessionId);

        var session = Assert.Single(http.Server.Services.GetRequiredService<SessionRegistry>().Current);
        Assert.True(session.IsAuthenticated);
        Assert.Equal("vscode", session.ClientLabel);
        Assert.Equal("test-http-client", session.ClientName);
    }

    [Fact]
    public async Task Each_HTTP_session_is_its_own_client_session_and_ends_with_the_observers_told()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var registry = http.Server.Services.GetRequiredService<SessionRegistry>();
        var a = await http.ConnectAsync(await http.CreateTokenAsync("agent-a"), ct);
        var b = await http.ConnectAsync(await http.CreateTokenAsync("agent-b"), ct);
        await a.CallToolAsync("list_profiles", cancellationToken: ct);
        await b.CallToolAsync("list_profiles", cancellationToken: ct);

        Assert.Equal(["agent-a", "agent-b"], registry.Current.Select(s => s.ClientLabel).Order(StringComparer.Ordinal));
        var ids = http.Server.Activity.Entries.Select(e => e.SessionId).Distinct().ToList();
        Assert.Equal(2, ids.Count);

        // Disposing the client sends DELETE: the session ends and the observers hear of it.
        await a.DisposeAsync();
        await WaitUntilAsync(() => registry.Current.Count == 1, ct);
        var ended = Assert.Single(http.Observer.Ended);
        Assert.Contains(ended, ids);
        Assert.Equal("agent-b", Assert.Single(registry.Current).ClientLabel);
    }

    [Fact]
    public async Task An_idle_session_ends_after_the_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync(idleTimeout: TimeSpan.FromMinutes(5));
        var registry = http.Server.Services.GetRequiredService<SessionRegistry>();
        // An open GET stream keeps a session alive; a client that went away has none.
        var client = await http.ConnectAsync(await http.CreateTokenAsync("idle"), ct, getStream: false);
        await client.CallToolAsync("list_profiles", cancellationToken: ct);
        var id = Assert.Single(registry.Current).SessionId;

        // The SDK checks for idle sessions every 5 seconds on the given time provider.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (registry.Current.Count > 0 && DateTime.UtcNow < deadline)
        {
            http.Server.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20, ct);
        }

        Assert.Empty(registry.Current);
        Assert.Equal([id], http.Observer.Ended);
    }

    [Fact]
    public async Task Revoking_a_token_refuses_it_and_ends_its_sessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var registry = http.Server.Services.GetRequiredService<SessionRegistry>();
        var revoked = await http.Tokens.CreateAsync("old-agent", ct);
        var kept = await http.CreateTokenAsync("kept-agent");
        var client = await http.ConnectAsync(revoked.Value, ct);
        var other = await http.ConnectAsync(kept, ct);
        await client.CallToolAsync("list_profiles", cancellationToken: ct);
        await other.CallToolAsync("list_profiles", cancellationToken: ct);

        await http.Tokens.RevokeAsync(revoked.Token.Id, ct);

        await WaitUntilAsync(() => registry.Current.Count == 1, ct);
        Assert.Equal("kept-agent", Assert.Single(registry.Current).ClientLabel);
        Assert.Single(http.Observer.Ended);

        using var raw = new HttpClient();
        using var response = await raw.SendAsync(HttpTestServer.InitializeRequest(http.Endpoint, revoked.Value), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_session_cannot_be_used_with_another_clients_token()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var first = await http.CreateTokenAsync("first");
        var second = await http.CreateTokenAsync("second");
        using var raw = new HttpClient();
        using var init = await raw.SendAsync(HttpTestServer.InitializeRequest(http.Endpoint, first), ct);
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        var sessionId = Assert.Single(init.Headers.GetValues("Mcp-Session-Id"));

        var request = HttpTestServer.InitializeRequest(http.Endpoint, second);
        request.Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json");
        request.Headers.Add("Mcp-Session-Id", sessionId);
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        using var hijack = await raw.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Forbidden, hijack.StatusCode);
        Assert.Empty(http.Server.Activity.Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("lmcp_wrong")]
    [InlineData("")]
    public async Task Requests_without_a_valid_token_are_401_with_no_detail(string? token)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        await http.CreateTokenAsync("real");
        using var raw = new HttpClient();

        var request = HttpTestServer.InitializeRequest(http.Endpoint, null);
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        }

        using var response = await raw.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Empty(http.Server.Services.GetRequiredService<SessionRegistry>().Current);
    }

    [Fact]
    public async Task An_MCP_client_without_a_token_or_with_a_wrong_one_cannot_connect()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        await http.CreateTokenAsync("real");

        await Assert.ThrowsAnyAsync<Exception>(() => http.ConnectAsync(null, ct));
        await Assert.ThrowsAnyAsync<Exception>(() => http.ConnectAsync("lmcp_guess", ct));
        Assert.Empty(http.Server.Services.GetRequiredService<SessionRegistry>().Current);
    }

    [Theory]
    [InlineData("evil.example:{port}")]
    [InlineData("127.0.0.1.nip.io:{port}")]
    [InlineData("127.0.0.1:1")]
    [InlineData("127.0.0.1")]
    public async Task A_foreign_Host_is_403_even_with_a_valid_token(string host)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var token = await http.CreateTokenAsync("real");
        using var raw = new HttpClient();
        var request = HttpTestServer.InitializeRequest(http.Endpoint, token);
        request.Headers.Host = host.Replace("{port}", http.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        using var response = await raw.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal(0, http.Tokens.VerifyCalls);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://127.0.0.1.nip.io:8080")]
    [InlineData("null")]
    [InlineData("file://")]
    public async Task A_foreign_Origin_is_403_even_with_a_valid_token(string origin)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var token = await http.CreateTokenAsync("real");
        using var raw = new HttpClient();
        var request = HttpTestServer.InitializeRequest(http.Endpoint, token);
        request.Headers.TryAddWithoutValidation("Origin", origin);

        using var response = await raw.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
    }

    [Theory]
    [InlineData("http://localhost:6274")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("http://[::1]:3000")]
    public async Task A_loopback_Origin_and_the_localhost_Host_are_accepted(string origin)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var token = await http.CreateTokenAsync("browser-tool");
        using var raw = new HttpClient();
        var request = HttpTestServer.InitializeRequest(http.Endpoint, token);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.Host = $"localhost:{http.Port}";

        using var response = await raw.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_IPv6_loopback_address_serves_too()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "No IPv6 on this machine.");
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var client = await http.ConnectAsync(await http.CreateTokenAsync("v6"), ct, new Uri($"http://[::1]:{http.Port}/mcp"));

        Success(await client.CallToolAsync("list_profiles", cancellationToken: ct));
    }

    [Fact]
    public async Task HTTP_is_off_by_default_and_nothing_listens()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.False(new HttpTransportOptions().Enabled);
        Assert.Equal(47821, new HttpTransportOptions().Port);

        await using var http = await HttpTestServer.StartAsync(enabled: false);

        Assert.Equal(HttpTransportState.Off, http.Status.State);
        Assert.Null(http.Host.ListeningPort);
        Assert.DoesNotContain(
            IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(),
            l => l.Port == http.Port && http.Port != 0);

        // The pipe works as before.
        var pipe = await http.Server.ConnectAsync("claude-code", ct);
        Success(await pipe.CallToolAsync("list_profiles", cancellationToken: ct));
    }

    [Fact]
    public async Task The_listener_binds_only_the_loopback_addresses()
    {
        await using var http = await HttpTestServer.StartAsync();

        Assert.Equal(HttpTransportState.Listening, http.Status.State);
        Assert.Equal($"http://127.0.0.1:{http.Port}/mcp", http.Status.EndpointUrl);
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(l => l.Port == http.Port).ToList();
        Assert.NotEmpty(listeners);
        Assert.All(listeners, l => Assert.True(IPAddress.IsLoopback(l.Address), $"Also listening on {l.Address}."));

        // And a non-loopback address of this machine gets no connection.
        var external = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (external is not null)
        {
            using var tcp = new TcpClient();
            await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(external, http.Port, TestContext.Current.CancellationToken).AsTask());
        }
    }

    [Fact]
    public async Task Turning_HTTP_off_stops_the_listener_and_ends_its_sessions_and_a_new_port_restarts_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync();
        var registry = http.Server.Services.GetRequiredService<SessionRegistry>();
        var token = await http.CreateTokenAsync("agent");
        var client = await http.ConnectAsync(token, ct);
        await client.CallToolAsync("list_profiles", cancellationToken: ct);
        var pipe = await http.Server.ConnectAsync("claude-code", ct);
        await pipe.CallToolAsync("list_profiles", cancellationToken: ct);
        Assert.Equal(2, registry.Current.Count);

        await http.Settings.SaveAsync(http.Settings.Current with { Enabled = false }, ct);
        await WaitUntilAsync(() => http.Status.State == HttpTransportState.Off, ct);

        Assert.Equal("claude-code", Assert.Single(registry.Current).ClientLabel); // the pipe session is untouched
        Assert.Single(http.Observer.Ended);
        using var raw = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => raw.SendAsync(HttpTestServer.InitializeRequest(http.Endpoint, token), ct));

        var newPort = HttpTestServer.FreePort();
        await http.Settings.SaveAsync(http.Settings.Current with { Enabled = true, Port = newPort }, ct);
        await WaitUntilAsync(() => http.Status.State == HttpTransportState.Listening, ct);
        Assert.Equal(newPort, http.Host.ListeningPort);
        var again = await http.ConnectAsync(token, ct);
        Success(await again.CallToolAsync("list_profiles", cancellationToken: ct));
    }

    [Fact]
    public async Task A_port_in_use_is_reported_and_does_not_stop_the_app()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var http = await HttpTestServer.StartAsync(enabled: false);
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            await http.Settings.SaveAsync(new HttpTransportOptions { Enabled = true, Port = port }, ct);
            await WaitUntilAsync(() => http.Status.State == HttpTransportState.Failed, ct);

            Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), http.Status.Message, StringComparison.Ordinal);
            var pipe = await http.Server.ConnectAsync("claude-code", ct);
            Success(await pipe.CallToolAsync("list_profiles", cancellationToken: ct));
        }
        finally
        {
            blocker.Stop();
        }
    }

    [Fact]
    public async Task Without_the_settings_service_HTTP_stays_off()
    {
        await using var server = await TestServer.StartAsync();
        var host = server.Services.GetRequiredService<HttpTransportHost>();

        await host.StartAsync(TestContext.Current.CancellationToken);

        Assert.Null(host.ListeningPort);
        Assert.Equal(HttpTransportState.Off, server.Services.GetRequiredService<HttpTransportStatus>().State);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
