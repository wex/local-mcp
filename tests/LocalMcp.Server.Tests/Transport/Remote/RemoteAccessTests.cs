using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Transport.Http;
using LocalMcp.Server.Transport.Remote;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Transport.Remote;

/// <summary>
/// The remote listener end to end (decision 0001, 4.3-4.5): the SDK's MCP client of both
/// protocol eras through the listener as a tunnel would forward it, and raw requests for the
/// refusals.
/// </summary>
public sealed class RemoteAccessTests
{
    private static QueryResult OneRow() => new([new ColumnInfo("id", "INT8")], [new JsonObject { ["id"] = 1 }], 1, false, 3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<RemoteTestServer> StartWithProfileAsync(bool withExtension = false, TimeSpan? idleTimeout = null)
    {
        var remote = await RemoteTestServer.StartAsync(withExtension: withExtension, profiles: [TestProfiles.Sqlite("main")], idleTimeout: idleTimeout);
        remote.Server.Runner.OnQuery = (_, _) => Task.FromResult(OneRow());
        return remote;
    }

    private static Dictionary<string, object?> Query() => Args(("profile", "main"), ("sql", "select 1"));

    // ----- Both protocol eras, both credential headers ------------------------------------

    [Theory]
    [InlineData(CredentialHeader.Bearer)]
    [InlineData(CredentialHeader.ApiKey)]
    public async Task A_legacy_client_initializes_and_queries_with_a_remote_token(CredentialHeader header)
    {
        await using var remote = await StartWithProfileAsync();
        var token = await remote.CreateTokenAsync("copilot-studio");

        var client = await remote.ConnectAsync(token.Value, Ct, header);

        Assert.NotNull(client.SessionId);
        Assert.Equal(RemoteTestServer.LegacyProtocol, client.NegotiatedProtocolVersion);
        Assert.Equal(WellKnownNames.ServerName, client.ServerInfo?.Name);
        Assert.Contains("db_query", (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name));
        Assert.Equal(1, Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct)).GetProperty("row_count").GetInt32());

        var session = Assert.Single(remote.Registry.Current);
        Assert.Equal(ClientOrigin.Remote, session.Origin);
        Assert.Equal(token.Token.Id, session.PrincipalId);
        Assert.Equal("copilot-studio", session.ClientLabel);
        Assert.True(session.IsAuthenticated);
        var entry = Assert.Single(remote.Server.Activity.Entries);
        Assert.Equal("copilot-studio", entry.Client);
        Assert.Equal(session.SessionId, entry.SessionId);
    }

    [Theory]
    [InlineData(CredentialHeader.Bearer)]
    [InlineData(CredentialHeader.ApiKey)]
    public async Task A_sessionless_2026_client_queries_with_a_remote_token(CredentialHeader header)
    {
        await using var remote = await StartWithProfileAsync();
        var token = await remote.CreateTokenAsync("claude-ai");

        var client = await remote.ConnectAsync(token.Value, Ct, header, protocolVersion: null);

        Assert.Null(client.SessionId);
        Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
        Assert.Contains("db_query", (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name));
        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));

        // Every sessionless request used the principal's one app session.
        var session = Assert.Single(remote.Registry.Current);
        Assert.Equal(ClientOrigin.Remote, session.Origin);
        Assert.Equal(token.Token.Id, session.PrincipalId);
        Assert.Equal(2, remote.Server.Activity.Entries.Count);
        Assert.All(remote.Server.Activity.Entries, e => Assert.Equal(session.SessionId, e.SessionId));
        Assert.Empty(remote.Observer.Ended);
    }

    // ----- One app session per principal -------------------------------------------------

    [Fact]
    public async Task Two_MCP_sessions_and_sessionless_requests_of_one_principal_share_one_app_session()
    {
        await using var remote = await StartWithProfileAsync();
        var token = await remote.CreateTokenAsync("chat");
        var first = await remote.ConnectAsync(token.Value, Ct);
        var second = await remote.ConnectAsync(token.Value, Ct, CredentialHeader.ApiKey);
        var sessionless = await remote.ConnectAsync(token.Value, Ct, protocolVersion: null);
        Assert.NotEqual(first.SessionId, second.SessionId);

        Success(await first.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await second.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await sessionless.CallToolAsync("db_query", Query(), cancellationToken: Ct));

        var session = Assert.Single(remote.Registry.Current);
        Assert.Single(remote.Server.Activity.Entries.Select(e => e.SessionId).Distinct());
        Assert.Equal(session.SessionId, remote.Server.Activity.Entries[0].SessionId);

        // The same workspace too: workspaces are keyed by the app session.
        var workspace = remote.Server.Workspaces.For(session.SessionId);
        Assert.Same(workspace, remote.Server.Workspaces.For(Assert.Single(remote.Registry.Current).SessionId));

        // Ending one MCP session (DELETE) leaves the app session alone.
        await first.DisposeAsync();
        await Task.Delay(100, Ct);
        Assert.Equal(session.SessionId, Assert.Single(remote.Registry.Current).SessionId);
        Assert.Empty(remote.Observer.Ended);
        Success(await second.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Assert.Single(remote.Server.Activity.Entries.Select(e => e.SessionId).Distinct());
    }

    [Fact]
    public async Task Two_principals_get_separate_app_sessions()
    {
        await using var remote = await StartWithProfileAsync();
        var a = await remote.ConnectAsync((await remote.CreateTokenAsync("agent-a")).Value, Ct);
        var b = await remote.ConnectAsync((await remote.CreateTokenAsync("agent-b")).Value, Ct, protocolVersion: null);

        Success(await a.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await b.CallToolAsync("db_query", Query(), cancellationToken: Ct));

        Assert.Equal(["agent-a", "agent-b"], remote.Registry.Current.Select(s => s.ClientLabel).Order(StringComparer.Ordinal));
        Assert.Equal(2, remote.Server.Activity.Entries.Select(e => e.SessionId).Distinct().Count());
        Assert.Equal(["agent-a", "agent-b"], remote.Server.Activity.Entries.Select(e => e.Client).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_legacy_session_cannot_be_used_with_another_principals_token()
    {
        await using var remote = await RemoteTestServer.StartAsync();
        var first = await remote.CreateTokenAsync("first");
        var second = await remote.CreateTokenAsync("second");
        using var raw = RemoteTestServer.RawClient();
        using var init = await raw.SendAsync(remote.InitializeRequest(first.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        var sessionId = Assert.Single(init.Headers.GetValues("Mcp-Session-Id"));

        var request = remote.InitializeRequest(second.Value);
        request.Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json");
        request.Headers.Add("Mcp-Session-Id", sessionId);
        request.Headers.Add("MCP-Protocol-Version", RemoteTestServer.LegacyProtocol);
        using var hijack = await raw.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, hijack.StatusCode);
    }

    // ----- The app session ends: idle, revoke, switch, OAuth revoke ----------------------

    [Fact]
    public async Task An_idle_app_session_ends_after_the_timeout_and_the_observers_are_told_once()
    {
        await using var remote = await StartWithProfileAsync(idleTimeout: TimeSpan.FromMinutes(5));
        var token = await remote.CreateTokenAsync("idle");
        var client = await remote.ConnectAsync(token.Value, Ct, getStream: false);
        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        var id = Assert.Single(remote.Registry.Current).SessionId;

        // Not yet: four minutes without a request.
        remote.Server.Time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(100, Ct);
        Assert.Single(remote.Registry.Current);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (remote.Registry.Current.Count > 0 && DateTime.UtcNow < deadline)
        {
            remote.Server.Time.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(20, Ct);
        }

        Assert.Empty(remote.Registry.Current);
        await WaitUntilAsync(() => remote.Observer.Ended.Count == 1, Ct);
        remote.Server.Time.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100, Ct);
        Assert.Equal([id], remote.Observer.Ended);

        // The client's next request opens a new app session.
        var again = await remote.ConnectAsync(token.Value, Ct, protocolVersion: null);
        Success(await again.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Assert.NotEqual(id, Assert.Single(remote.Registry.Current).SessionId);
    }

    [Fact]
    public async Task Revoking_a_remote_token_ends_its_app_session_once_and_refuses_it()
    {
        await using var remote = await StartWithProfileAsync();
        var revoked = await remote.CreateTokenAsync("old-agent");
        var kept = await remote.CreateTokenAsync("kept-agent");
        var a1 = await remote.ConnectAsync(revoked.Value, Ct);
        var a2 = await remote.ConnectAsync(revoked.Value, Ct, protocolVersion: null);
        var b = await remote.ConnectAsync(kept.Value, Ct);
        Success(await a1.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await a2.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await b.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        var revokedSession = remote.Registry.Current.Single(s => s.PrincipalId == revoked.Token.Id).SessionId;

        await remote.Tokens.RevokeAsync(revoked.Token.Id, Ct);

        await WaitUntilAsync(() => remote.Registry.Current.Count == 1, Ct);
        Assert.Equal("kept-agent", Assert.Single(remote.Registry.Current).ClientLabel);
        await Task.Delay(100, Ct);
        Assert.Equal([revokedSession], remote.Observer.Ended);

        using var raw = RemoteTestServer.RawClient();
        using var response = await raw.SendAsync(remote.InitializeRequest(revoked.Value), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Success(await b.CallToolAsync("db_query", Query(), cancellationToken: Ct));
    }

    [Fact]
    public async Task The_switch_stops_the_listener_and_ends_every_remote_session_but_not_the_pipe()
    {
        await using var remote = await StartWithProfileAsync();
        var token = await remote.CreateTokenAsync("agent");
        var other = await remote.CreateTokenAsync("other");
        Success(await (await remote.ConnectAsync(token.Value, Ct)).CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await (await remote.ConnectAsync(other.Value, Ct, protocolVersion: null)).CallToolAsync("db_query", Query(), cancellationToken: Ct));
        var pipe = await remote.Server.ConnectAsync("claude-code", Ct);
        Success(await pipe.CallToolAsync("list_profiles", cancellationToken: Ct));
        var remoteIds = remote.RemoteSessions.Select(s => s.SessionId).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, remoteIds.Count);

        await remote.Settings.SaveAsync(remote.Settings.Current with { Enabled = false }, Ct);
        await WaitUntilAsync(() => remote.Status.State == RemoteAccessState.Off && remote.Host.ListeningPort is null, Ct);

        Assert.Empty(remote.RemoteSessions);
        Assert.Equal("claude-code", Assert.Single(remote.Registry.Current).ClientLabel);
        Assert.Equal(remoteIds, remote.Observer.Ended.Order(StringComparer.Ordinal));
        using var raw = RemoteTestServer.RawClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => raw.SendAsync(remote.InitializeRequest(token.Value), Ct));

        // On again: a new listener and a new app session.
        await remote.Settings.SaveAsync(remote.Settings.Current with { Enabled = true }, Ct);
        await WaitUntilAsync(() => remote.Status.State == RemoteAccessState.Listening, Ct);
        Success(await (await remote.ConnectAsync(token.Value, Ct)).CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Assert.DoesNotContain(Assert.Single(remote.RemoteSessions).SessionId, remoteIds);
    }

    [Fact]
    public async Task Revoking_an_OAuth_client_ends_its_app_session()
    {
        await using var remote = await StartWithProfileAsync(withExtension: true);
        var clientId = Guid.NewGuid();
        var accessToken = remote.Extension!.Issue(clientId, "chatgpt");
        var client = await remote.ConnectAsync(accessToken, Ct);
        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        var session = Assert.Single(remote.Registry.Current);
        Assert.Equal(clientId, session.PrincipalId);
        Assert.Equal("chatgpt", session.ClientLabel);

        await remote.OAuthClients.RevokeAsync(clientId, Ct);

        await WaitUntilAsync(() => remote.Registry.Current.Count == 0, Ct);
        Assert.Equal([session.SessionId], remote.Observer.Ended);
    }

    // ----- Host, Origin and credentials ---------------------------------------------------

    [Theory]
    [InlineData("tunnel.example.test")] // ngrok, Cloudflare with httpHostHeader unset, Tailscale
    [InlineData("tunnel.example.test:443")]
    [InlineData("TUNNEL.Example.test")]
    [InlineData("localhost:{port}")] // Dev Tunnels' rewrite, configured
    public async Task The_public_host_and_a_configured_rewrite_are_accepted(string host)
    {
        await using var remote = await RemoteTestServer.StartAsync();
        var token = await remote.CreateTokenAsync("tunnel");
        using var raw = RemoteTestServer.RawClient(host.Replace("{port}", Port(remote), StringComparison.Ordinal));

        using var response = await raw.SendAsync(remote.InitializeRequest(token.Value), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("tunnel.example.test:8443")]
    [InlineData("tunnel.example.test.evil.example")]
    [InlineData("127.0.0.1:{port}")]
    [InlineData("[::1]:{port}")]
    [InlineData("localhost")]
    [InlineData("localhost:1")]
    public async Task Any_other_Host_is_403_with_no_body_even_with_a_valid_token(string host)
    {
        await using var remote = await RemoteTestServer.StartAsync();
        var token = await remote.CreateTokenAsync("tunnel");
        using var raw = RemoteTestServer.RawClient(host.Replace("{port}", Port(remote), StringComparison.Ordinal));

        using var response = await raw.SendAsync(remote.InitializeRequest(token.Value), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(0, remote.Tokens.VerifyCalls);
        Assert.Empty(remote.Registry.Current);
    }

    [Fact]
    public async Task A_Dev_Tunnels_client_through_the_rewrite_works_end_to_end()
    {
        await using var remote = await StartWithProfileAsync();
        var token = await remote.CreateTokenAsync("devtunnel");

        var client = await remote.ConnectAsync(token.Value, Ct, host: remote.Rewrite);

        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
    }

    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("https://tunnel.example.test", HttpStatusCode.OK)]
    [InlineData("https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("http://tunnel.example.test", HttpStatusCode.Forbidden)]
    [InlineData("https://tunnel.example.test:8443", HttpStatusCode.Forbidden)]
    [InlineData("http://localhost:3000", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    public async Task Origin_must_be_absent_or_the_public_origin(string? origin, HttpStatusCode expected)
    {
        await using var remote = await RemoteTestServer.StartAsync();
        var token = await remote.CreateTokenAsync("browser");
        using var raw = RemoteTestServer.RawClient();
        var request = remote.InitializeRequest(token.Value);
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        using var response = await raw.SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task A_local_token_is_refused_on_the_remote_listener()
    {
        await using var remote = await RemoteTestServer.StartAsync();
        var local = await remote.CreateTokenAsync("vscode", ClientTokenKind.Local);
        using var raw = RemoteTestServer.RawClient();

        using var bearer = await raw.SendAsync(remote.InitializeRequest(local.Value), Ct);
        using var apiKey = await raw.SendAsync(remote.InitializeRequest(local.Value, CredentialHeader.ApiKey), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, bearer.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, apiKey.StatusCode);
        Assert.Empty(await bearer.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("Bearer", bearer.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Null(bearer.Headers.WwwAuthenticate.Single().Parameter);
        Assert.Empty(remote.Registry.Current);
        await Assert.ThrowsAnyAsync<Exception>(() => remote.ConnectAsync(local.Value, Ct));
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("access_token")]
    [InlineData("token")]
    public async Task A_token_in_the_query_string_is_never_accepted(string parameter)
    {
        await using var remote = await RemoteTestServer.StartAsync();
        var token = await remote.CreateTokenAsync("copilot");
        using var raw = RemoteTestServer.RawClient();

        using var response = await raw.SendAsync(remote.InitializeRequest(null, path: $"{HttpTransportOptions.EndpointPath}?{parameter}={token.Value}"), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, remote.Tokens.VerifyCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("lmcp_wrong")]
    public async Task Without_an_OAuth_extension_the_challenge_is_bare_and_there_is_no_metadata(string? credential)
    {
        await using var remote = await RemoteTestServer.StartAsync();
        using var raw = RemoteTestServer.RawClient();

        using var response = await raw.SendAsync(remote.InitializeRequest(credential), Ct);
        using var metadata = await raw.GetAsync(new Uri(remote.Endpoint, RemoteRequestGuard.ResourceMetadataPath), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Null(challenge.Parameter);
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
    }

    // ----- OAuth extension: PRM, challenge, tokens, endpoints -----------------------------

    [Fact]
    public async Task With_an_OAuth_extension_401_points_at_the_protected_resource_metadata()
    {
        await using var remote = await RemoteTestServer.StartAsync(withExtension: true);
        using var raw = RemoteTestServer.RawClient(remote.Rewrite);

        using var response = await raw.SendAsync(remote.InitializeRequest(null), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Equal("resource_metadata=\"https://tunnel.example.test/.well-known/oauth-protected-resource/mcp\"", challenge.Parameter);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Theory]
    [InlineData("/.well-known/oauth-protected-resource/mcp")]
    [InlineData("/.well-known/oauth-protected-resource")]
    public async Task The_protected_resource_metadata_names_the_issuer_and_is_built_from_the_public_URL(string path)
    {
        await using var remote = await RemoteTestServer.StartAsync(withExtension: true);

        // Asked through the Dev Tunnels rewrite: the document still names the public URL.
        using var raw = RemoteTestServer.RawClient(remote.Rewrite);
        using var response = await raw.GetAsync(new Uri(remote.Endpoint, path), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("https://tunnel.example.test/mcp", json.RootElement.GetProperty("resource").GetString());
        Assert.Equal(["https://tunnel.example.test/"], json.RootElement.GetProperty("authorization_servers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["header"], json.RootElement.GetProperty("bearer_methods_supported").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Access_tokens_the_extension_accepts_work_for_both_eras_and_name_the_public_resource()
    {
        await using var remote = await StartWithProfileAsync(withExtension: true);
        remote.Extension!.ExpectedResource = new Uri("https://tunnel.example.test/mcp");
        var clientId = Guid.NewGuid();
        var accessToken = remote.Extension.Issue(clientId, "chatgpt");

        var legacy = await remote.ConnectAsync(accessToken, Ct, host: remote.Rewrite);
        var modern = await remote.ConnectAsync(accessToken, Ct, protocolVersion: null);
        Success(await legacy.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Success(await modern.CallToolAsync("db_query", Query(), cancellationToken: Ct));

        var session = Assert.Single(remote.Registry.Current);
        Assert.Equal(clientId, session.PrincipalId);
        Assert.All(remote.Extension.Resources, r => Assert.Equal("https://tunnel.example.test/mcp", r.AbsoluteUri));

        // Access tokens are bearer tokens only, not API keys.
        using var raw = RemoteTestServer.RawClient();
        using var apiKey = await raw.SendAsync(remote.InitializeRequest(accessToken, CredentialHeader.ApiKey), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, apiKey.StatusCode);
    }

    [Fact]
    public async Task Remote_tokens_still_work_with_an_extension_registered()
    {
        await using var remote = await StartWithProfileAsync(withExtension: true);
        var token = await remote.CreateTokenAsync("copilot");

        var client = await remote.ConnectAsync(token.Value, Ct, CredentialHeader.ApiKey);

        Success(await client.CallToolAsync("db_query", Query(), cancellationToken: Ct));
        Assert.Empty(remote.Extension!.Resources);
    }

    [Fact]
    public async Task The_extensions_endpoints_need_no_bearer_but_do_need_the_Host()
    {
        await using var remote = await RemoteTestServer.StartAsync(withExtension: true);
        using var good = RemoteTestServer.RawClient();
        using var evil = RemoteTestServer.RawClient("evil.example");
        var ping = new Uri(remote.Endpoint, FakeRemoteAuthExtension.PingPath);

        using var ok = await good.GetAsync(ping, Ct);
        using var refused = await evil.GetAsync(ping, Ct);
        using var prm = await evil.GetAsync(new Uri(remote.Endpoint, RemoteRequestGuard.ResourceMetadataPath), Ct);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("pong", await ok.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, prm.StatusCode);
    }

    // ----- Lockout -------------------------------------------------------------------------

    [Fact]
    public async Task A_burst_of_failed_authentications_locks_the_listener_for_a_while()
    {
        await using var remote = await RemoteTestServer.StartAsync(withExtension: true);
        var token = await remote.CreateTokenAsync("real");
        using var raw = RemoteTestServer.RawClient();

        // Requests without a credential (OAuth discovery) are not failures.
        for (var i = 0; i < 20; i++)
        {
            using var anonymous = await raw.SendAsync(remote.InitializeRequest(null), Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        for (var i = 0; i < FailedAuthLockout.DefaultMaxFailures; i++)
        {
            using var wrong = await raw.SendAsync(remote.InitializeRequest($"lmcp_guess_{i}", i % 2 == 0 ? CredentialHeader.Bearer : CredentialHeader.ApiKey), Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        var verifies = remote.Tokens.VerifyCalls;
        using var locked = await raw.SendAsync(remote.InitializeRequest(token.Value), Ct);
        using var lockedPing = await raw.GetAsync(new Uri(remote.Endpoint, FakeRemoteAuthExtension.PingPath), Ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.NotNull(locked.Headers.RetryAfter?.Delta);
        Assert.Empty(await locked.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(HttpStatusCode.TooManyRequests, lockedPing.StatusCode);
        Assert.Equal(verifies, remote.Tokens.VerifyCalls); // no guessing while locked
        Assert.True(remote.Status.IsLocked(remote.Server.Time));

        remote.Server.Time.Advance(FailedAuthLockout.DefaultLockDuration);

        Assert.False(remote.Status.IsLocked(remote.Server.Time));
        using var again = await raw.SendAsync(remote.InitializeRequest(token.Value), Ct);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public void Failures_spread_over_time_do_not_lock()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var lockout = new FailedAuthLockout(time, maxFailures: 3, window: TimeSpan.FromMinutes(1), lockDuration: TimeSpan.FromMinutes(5));

        Assert.False(lockout.RecordFailure());
        time.Advance(TimeSpan.FromSeconds(40));
        Assert.False(lockout.RecordFailure());
        time.Advance(TimeSpan.FromSeconds(40));
        Assert.False(lockout.RecordFailure()); // the first one is out of the window
        Assert.False(lockout.IsLocked(out _));
        Assert.True(lockout.RecordFailure());
        Assert.True(lockout.IsLocked(out var retryAfter));
        Assert.Equal(TimeSpan.FromMinutes(5), retryAfter);
    }

    // ----- Off by default, loopback only, port in use -------------------------------------

    [Fact]
    public async Task Remote_access_is_off_by_default_and_nothing_listens()
    {
        Assert.False(new RemoteAccessOptions().Enabled);
        Assert.Equal(47822, new RemoteAccessOptions().Port);

        await using var remote = await RemoteTestServer.StartAsync(enabled: false);

        Assert.Equal(RemoteAccessState.Off, remote.Status.State);
        Assert.Null(remote.Host.ListeningPort);
        Assert.DoesNotContain(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), l => l.Port == remote.Port);
        var pipe = await remote.Server.ConnectAsync("claude-code", Ct);
        Success(await pipe.CallToolAsync("list_profiles", cancellationToken: Ct));
    }

    [Fact]
    public async Task Without_the_settings_service_remote_access_stays_off()
    {
        await using var server = await TestServer.StartAsync();
        var host = server.Services.GetRequiredService<RemoteAccessHost>();

        await host.StartAsync(Ct);

        Assert.Null(host.ListeningPort);
        Assert.Equal(RemoteAccessState.Off, server.Services.GetRequiredService<RemoteAccessStatus>().State);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task The_listener_binds_only_the_loopback_addresses()
    {
        await using var remote = await RemoteTestServer.StartAsync();

        Assert.Equal(RemoteAccessState.Listening, remote.Status.State);
        Assert.Equal("https://tunnel.example.test/mcp", remote.Status.PublicEndpointUrl);
        Assert.Equal($"http://127.0.0.1:{remote.Port}", remote.Status.LocalUrl);
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(l => l.Port == remote.Port).ToList();
        Assert.NotEmpty(listeners);
        Assert.All(listeners, l => Assert.True(IPAddress.IsLoopback(l.Address), $"Also listening on {l.Address}."));

        var external = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (external is not null)
        {
            using var tcp = new TcpClient();
            await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(external, remote.Port, Ct).AsTask());
        }
    }

    [Fact]
    public async Task The_IPv6_loopback_address_serves_too()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "No IPv6 on this machine.");
        await using var remote = await RemoteTestServer.StartAsync();
        var token = await remote.CreateTokenAsync("v6");
        using var raw = RemoteTestServer.RawClient();

        var request = remote.InitializeRequest(token.Value);
        request.RequestUri = new Uri($"http://[::1]:{remote.Port}/mcp");

        using var response = await raw.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_port_in_use_is_reported_and_does_not_stop_the_app()
    {
        await using var remote = await RemoteTestServer.StartAsync(enabled: false);
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            await remote.Settings.SaveAsync(remote.Settings.Current with { Enabled = true, Port = port }, Ct);
            await WaitUntilAsync(() => remote.Status.State == RemoteAccessState.Failed, Ct);

            Assert.Contains(port.ToString(CultureInfo.InvariantCulture), remote.Status.Message, StringComparison.Ordinal);
            var pipe = await remote.Server.ConnectAsync("claude-code", Ct);
            Success(await pipe.CallToolAsync("list_profiles", cancellationToken: Ct));
        }
        finally
        {
            blocker.Stop();
        }
    }

    private static string Port(RemoteTestServer remote) => remote.Port.ToString(CultureInfo.InvariantCulture);
}
