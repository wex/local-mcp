using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Remote.OAuth;
using static LocalMcp.Server.Tests.Transport.Remote.OAuth.OAuthTestHost;

namespace LocalMcp.Server.Tests.Transport.Remote.OAuth;

/// <summary>
/// Whole flows against the endpoints, in the request shapes ChatGPT (CIMD public client) and
/// Claude (DCR public client) document, and a DCR confidential client as Microsoft's use.
/// </summary>
public sealed class OAuthFlowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Uri McpResource = new(Resource);

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "The grant store uses DPAPI.");

    private static ClientPolicy ApprovedPolicy { get; } = new() { AllowedProfiles = ["sales"] };

    private static async Task<OAuthTestHost> StartAsync(OAuthServerOptions? options = null)
    {
        RequireWindows();
        var host = await OAuthTestHost.StartAsync(options);
        host.Consent.Decision = new ConsentDecision(true, "chatgpt", ApprovedPolicy);
        return host;
    }

    private static KeyValuePair<string, string> P(string name, string value) => new(name, value);

    private static async Task<(string Code, string Verifier)> AuthorizeChatGptAsync(OAuthTestHost host, string? state = "st-123")
    {
        var (verifier, challenge) = Pkce();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var redirect = await host.AuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, challenge, state, scope: "openid offline_access"));
        var query = QueryOf(redirect);
        Assert.StartsWith(ChatGptRedirect + "?", redirect.AbsoluteUri, StringComparison.Ordinal);
        return (query["code"], verifier);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> ExchangeAsync(OAuthTestHost host, string code, string verifier, string clientId = ChatGptClientId, string redirect = ChatGptRedirect, string? resource = Resource)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            P("grant_type", "authorization_code"),
            P("code", code),
            P("redirect_uri", redirect),
            P("client_id", clientId),
            P("code_verifier", verifier),
        };
        if (resource is not null)
        {
            form.Add(P("resource", resource));
        }

        return host.PostFormAsync(OAuthAuthorizationServer.TokenPath, form);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> RefreshAsync(OAuthTestHost host, string refreshToken, string clientId = ChatGptClientId) =>
        host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", refreshToken), P("client_id", clientId), P("resource", Resource)]);

    [Fact]
    public async Task Metadata_names_the_public_issuer_and_what_ChatGPT_and_Claude_require()
    {
        await using var host = await StartAsync();
        using var response = await host.Http.GetAsync(OAuthAuthorizationServer.MetadataPath, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;

        Assert.Equal(Issuer, json.GetProperty("issuer").GetString());
        Assert.Equal(Issuer, host.Server.Issuer(new Uri(PublicBase)).AbsoluteUri);
        Assert.Equal("https://mcp.example.test/oauth/authorize", json.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("https://mcp.example.test/oauth/token", json.GetProperty("token_endpoint").GetString());
        Assert.Equal("https://mcp.example.test/oauth/register", json.GetProperty("registration_endpoint").GetString());
        Assert.Equal(["S256"], json.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["none", "client_secret_post", "client_secret_basic"], json.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(e => e.GetString()));
        Assert.True(json.GetProperty("client_id_metadata_document_supported").GetBoolean());
        Assert.True(json.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        Assert.Equal(["code"], json.GetProperty("response_types_supported").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task ChatGPT_connects_with_its_metadata_document_and_refreshes()
    {
        await using var host = await StartAsync();
        var (verifier, challenge) = Pkce();
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, challenge, "st-123", scope: "openid email"));
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.NotNull(page.Cookie);
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        var request = Assert.Single(host.Consent.Requests);
        Assert.Equal("ChatGPT", request.ClientName);
        Assert.Equal(ChatGptClientId, request.ClientId);
        Assert.Equal("chatgpt.com", request.RedirectHost);
        Assert.Matches("^[A-Z2-9]{3}-[A-Z2-9]{3}$", request.Code);
        Assert.Contains(request.Code, page.Html, StringComparison.Ordinal);

        var redirect = await host.WaitForRedirectAsync(page);
        var query = QueryOf(redirect);
        Assert.Equal("st-123", query["state"]);
        Assert.Equal(Issuer, query["iss"]);
        Assert.False(host.Pairing.IsOpen);

        var client = Assert.Single(await host.Store.ListAsync(Ct));
        Assert.Equal("chatgpt", client.Label);
        Assert.Equal("chatgpt.com", client.RedirectHost);
        Assert.Equal(ApprovedPolicy, host.Policies.Get(client.Id));

        var (status, tokens) = await ExchangeAsync(host, query["code"], verifier);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Bearer", tokens.GetProperty("token_type").GetString());
        Assert.Equal(3600, tokens.GetProperty("expires_in").GetInt32());
        var access = tokens.GetProperty("access_token").GetString()!;
        var refresh = tokens.GetProperty("refresh_token").GetString()!;

        var principal = await host.Server.ValidateAccessTokenAsync(access, McpResource, Ct);
        Assert.Equal(new LocalMcp.Server.Transport.Remote.RemotePrincipal(client.Id, "chatgpt"), principal);
        Assert.Null(await host.Server.ValidateAccessTokenAsync(access, new Uri("https://mcp.example.test/other"), Ct));

        var (refreshStatus, refreshed) = await RefreshAsync(host, refresh);
        Assert.Equal(HttpStatusCode.OK, refreshStatus);
        Assert.NotEqual(refresh, refreshed.GetProperty("refresh_token").GetString());
        Assert.NotNull(await host.Server.ValidateAccessTokenAsync(refreshed.GetProperty("access_token").GetString()!, McpResource, Ct));
    }

    [Fact]
    public async Task Claude_registers_as_a_public_client_and_connects()
    {
        await using var host = await StartAsync();
        host.Consent.Decision = new ConsentDecision(true, "claude", ApprovedPolicy);
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        var (status, registration) = await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, """
            {"client_name":"Claude","redirect_uris":["https://claude.ai/api/mcp/auth_callback"],
             "grant_types":["authorization_code","refresh_token"],"response_types":["code"],
             "token_endpoint_auth_method":"none","scope":"","logo_uri":"https://claude.ai/logo.png"}
            """);
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.False(registration.TryGetProperty("client_secret", out _));
        Assert.False(registration.TryGetProperty("logo_uri", out _));
        Assert.Equal("none", registration.GetProperty("token_endpoint_auth_method").GetString());
        var clientId = registration.GetProperty("client_id").GetString()!;

        var (verifier, challenge) = Pkce();
        var redirect = await host.AuthorizeAsync(AuthorizeQuery(clientId, ClaudeRedirect, challenge));
        Assert.Equal("Claude", Assert.Single(host.Consent.Requests).ClientName);
        var code = QueryOf(redirect)["code"];

        var (tokenStatus, tokens) = await ExchangeAsync(host, code, verifier, clientId, ClaudeRedirect);
        Assert.Equal(HttpStatusCode.OK, tokenStatus);
        var principal = await host.Server.ValidateAccessTokenAsync(tokens.GetProperty("access_token").GetString()!, McpResource, Ct);
        Assert.Equal("claude", principal?.Label);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_confidential_client_authenticates_with_its_secret(bool basic)
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var (status, registration) = await host.PostJsonAsync(
            OAuthAuthorizationServer.RegisterPath,
            """{"client_name":"Copilot","redirect_uris":["https://chatgpt.com/connector/oauth/cb1"]}""");
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("client_secret_basic", registration.GetProperty("token_endpoint_auth_method").GetString());
        Assert.Equal(0, registration.GetProperty("client_secret_expires_at").GetInt32());
        var clientId = registration.GetProperty("client_id").GetString()!;
        var secret = registration.GetProperty("client_secret").GetString()!;

        var (verifier, challenge) = Pkce();
        var code = QueryOf(await host.AuthorizeAsync(AuthorizeQuery(clientId, "https://chatgpt.com/connector/oauth/cb1", challenge)))["code"];

        // Without the secret, and with a wrong one, the client is refused; the code survives neither attempt.
        var form = new List<KeyValuePair<string, string>> { P("grant_type", "authorization_code"), P("code", code), P("code_verifier", verifier), P("client_id", clientId) };
        var (noSecret, noSecretBody) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, form);
        Assert.Equal(HttpStatusCode.Unauthorized, noSecret);
        Assert.Equal("invalid_client", noSecretBody.GetProperty("error").GetString());
        var (wrong, _) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [.. form, P("client_secret", secret + "x")]);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong);

        (HttpStatusCode Status, JsonElement Body) result;
        if (basic)
        {
            var header = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString(secret)}")));
            result = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, form.Where(f => f.Key != "client_id"), header);
        }
        else
        {
            result = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [.. form, P("client_secret", secret)]);
        }

        Assert.Equal(HttpStatusCode.OK, result.Status);

        // Refreshing needs the secret too.
        var refresh = result.Body.GetProperty("refresh_token").GetString()!;
        var (refreshNoSecret, _) = await RefreshAsync(host, refresh, clientId);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshNoSecret);
        var (refreshOk, _) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", refresh), P("client_id", clientId), P("client_secret", secret)]);
        Assert.Equal(HttpStatusCode.OK, refreshOk);
    }

    [Fact]
    public async Task Outside_the_pairing_window_authorize_and_register_refuse_without_redirecting()
    {
        await using var host = await StartAsync();
        var (_, challenge) = Pkce();

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, challenge));
        Assert.Equal(HttpStatusCode.Forbidden, page.Status);
        Assert.Null(page.Location);
        Assert.Null(page.Cookie);
        Assert.Empty(host.Consent.Requests);
        Assert.Equal(0, host.Metadata.Lookups);

        var (status, body) = await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, """{"redirect_uris":["https://claude.ai/api/mcp/auth_callback"],"token_endpoint_auth_method":"none"}""");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("access_denied", body.GetProperty("error").GetString());

        // The window closes by itself after its time.
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        host.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.Forbidden, (await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, challenge))).Status);
    }

    [Theory]
    [InlineData(ChatGptClientId, "https://chatgpt.com/other_redirect")] // not in the document
    [InlineData(ChatGptClientId, "https://evil.example/cb")]
    [InlineData("https://chatgpt.com/unknown/client.json", ChatGptRedirect)] // no document
    [InlineData("lmcp_client_unknown", ChatGptRedirect)] // not registered
    [InlineData("http://chatgpt.com/oauth/client.json", ChatGptRedirect)]
    public async Task An_unknown_client_or_unregistered_redirect_gets_a_page_not_a_redirect(string clientId, string redirect)
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var (_, challenge) = Pkce();

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(clientId, redirect, challenge));

        Assert.Equal(HttpStatusCode.BadRequest, page.Status);
        Assert.Null(page.Location);
        Assert.Empty(host.Consent.Requests);
    }

    [Fact]
    public async Task A_document_that_lists_a_redirect_on_another_host_cannot_use_it()
    {
        await using var host = await StartAsync();
        const string id = "https://client.example/meta.json";
        host.Metadata.Serve(id, """{"client_id":"https://client.example/meta.json","redirect_uris":["https://client.example/cb"]}""");
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var (_, challenge) = Pkce();

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(id, "https://client.example/cb", challenge));

        Assert.Equal(HttpStatusCode.BadRequest, page.Status);
        Assert.Null(page.Location);
        Assert.Contains("chatgpt.com, claude.ai, claude.com", page.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "S256", "invalid_request")] // no challenge
    [InlineData("CHALLENGE", null, "invalid_request")] // no method: plain by default
    [InlineData("CHALLENGE", "plain", "invalid_request")]
    [InlineData("short", "S256", "invalid_request")]
    public async Task PKCE_S256_is_required(string? challenge, string? method, string error)
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var real = Pkce().Challenge;

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, challenge == "CHALLENGE" ? real : challenge, method: method));

        Assert.Equal(HttpStatusCode.Found, page.Status);
        var query = QueryOf(page.Location!);
        Assert.StartsWith(ChatGptRedirect + "?", page.Location!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal(error, query["error"]);
        Assert.Equal("st-123", query["state"]);
        Assert.Equal(Issuer, query["iss"]);
        Assert.False(query.ContainsKey("code"));
        Assert.Empty(host.Consent.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://mcp.example.test")]
    [InlineData("https://mcp.example.test/other")]
    [InlineData("https://evil.example/mcp")]
    [InlineData("not a url")]
    public async Task The_resource_must_be_this_servers_mcp_endpoint(string? resource)
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge, resource: resource));

        Assert.Equal(HttpStatusCode.Found, page.Status);
        Assert.Equal("invalid_target", QueryOf(page.Location!)["error"]);
        Assert.Empty(host.Consent.Requests);
    }

    [Fact]
    public async Task Only_response_type_code_is_accepted()
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge, responseType: "token"));

        Assert.Equal("unsupported_response_type", QueryOf(page.Location!)["error"]);
    }

    [Fact]
    public async Task A_repeated_parameter_is_refused_with_a_page()
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var query = AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge) + "&redirect_uri=" + Uri.EscapeDataString("https://evil.example/cb");

        var page = await host.OpenAuthorizeAsync(query);

        Assert.Equal(HttpStatusCode.BadRequest, page.Status);
        Assert.Null(page.Location);
    }

    [Fact]
    public async Task Denied_consent_redirects_with_access_denied_and_approves_nothing()
    {
        await using var host = await StartAsync();
        host.Consent.Decision = ConsentDecision.Denied;
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        var redirect = await host.AuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge));

        var query = QueryOf(redirect);
        Assert.Equal("access_denied", query["error"]);
        Assert.Equal("st-123", query["state"]);
        Assert.Equal(Issuer, query["iss"]);
        Assert.False(query.ContainsKey("code"));
        Assert.Empty(await host.Store.ListAsync(Ct));
        Assert.True(host.Pairing.IsOpen);
    }

    [Fact]
    public async Task Consent_that_is_not_answered_in_five_minutes_is_denied()
    {
        await using var host = await StartAsync(new OAuthServerOptions { AbandonAfter = TimeSpan.FromHours(1) });
        host.Consent.Hang = true;
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge));
        Assert.Equal(HttpStatusCode.OK, page.Status);

        host.Time.Advance(TimeSpan.FromMinutes(5));
        var redirect = await host.WaitForRedirectAsync(page);

        Assert.Equal("access_denied", QueryOf(redirect)["error"]);
        Assert.Equal("The request was not approved in time.", QueryOf(redirect)["error_description"]);
        Assert.Empty(await host.Store.ListAsync(Ct));
    }

    [Fact]
    public async Task A_browser_that_stops_waiting_closes_the_consent_dialog()
    {
        await using var host = await StartAsync();
        host.Consent.Hang = true;
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge));

        // No polls for 45 s: the browser has gone; the dialog is cancelled and the slot freed.
        for (var i = 0; i < 10; i++)
        {
            host.Time.Advance(TimeSpan.FromSeconds(5));
        }

        var redirect = await host.WaitForRedirectAsync(page);
        Assert.Equal("access_denied", QueryOf(redirect)["error"]);
        Assert.Equal("The request was cancelled.", QueryOf(redirect)["error_description"]);
    }

    [Fact]
    public async Task Closing_the_pairing_window_cancels_a_waiting_consent()
    {
        await using var host = await StartAsync();
        host.Consent.Hang = true;
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge));

        host.Pairing.Close();

        Assert.Equal("access_denied", QueryOf(await host.WaitForRedirectAsync(page))["error"]);
        Assert.Empty(await host.Store.ListAsync(Ct));
    }

    [Fact]
    public async Task Only_one_consent_waits_at_a_time_and_only_its_browser_gets_the_answer()
    {
        await using var host = await StartAsync();
        host.Consent.Hang = true;
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var first = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge));
        Assert.Equal(HttpStatusCode.OK, first.Status);

        var second = await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge));
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Single(host.Consent.Requests);

        // Another browser (no cookie, or another one) cannot collect the outcome.
        using (var noCookie = await host.Http.GetAsync(first.WaitUrl, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noCookie.StatusCode);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, first.WaitUrl))
        {
            request.Headers.Add("Cookie", OAuthAuthorizationServer.BrowserCookie + "=forged");
            using var forged = await host.Http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
        }

        using (var unknown = await host.Http.GetAsync(OAuthAuthorizationServer.WaitPath + "?request=guess", Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
    }

    [Fact]
    public async Task A_wrong_verifier_or_another_client_redirect_or_resource_is_invalid_grant()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);

        var (status, body) = await ExchangeAsync(host, code, Pkce().Verifier);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());

        // The code was spent by the failed attempt.
        Assert.Equal("invalid_grant", (await ExchangeAsync(host, code, verifier)).Body.GetProperty("error").GetString());

        host.Pairing.Open(TimeSpan.FromMinutes(10));
        (code, verifier) = await AuthorizeChatGptAsync(host);
        Assert.Equal("invalid_grant", (await ExchangeAsync(host, code, verifier, redirect: "https://chatgpt.com/connector/oauth/other")).Body.GetProperty("error").GetString());

        (code, verifier) = await AuthorizeChatGptAsync(host);
        Assert.Equal("invalid_grant", (await ExchangeAsync(host, code, verifier, clientId: "https://claude.ai/oauth/client.json")).Body.GetProperty("error").GetString());

        (code, verifier) = await AuthorizeChatGptAsync(host);
        Assert.Equal("invalid_target", (await ExchangeAsync(host, code, verifier, resource: "https://mcp.example.test/other")).Body.GetProperty("error").GetString());

        // Sending the challenge itself as the verifier (the plain method) fails too.
        (code, verifier) = await AuthorizeChatGptAsync(host);
        var challenge = OAuthRandom.Base64Url(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        Assert.Equal("invalid_grant", (await ExchangeAsync(host, code, challenge)).Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_resource_may_be_left_out_at_the_token_endpoint()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);
        var (status, body) = await ExchangeAsync(host, code, verifier, resource: null);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotNull(await host.Server.ValidateAccessTokenAsync(body.GetProperty("access_token").GetString()!, McpResource, Ct));
    }

    [Fact]
    public async Task A_reused_code_is_refused_and_revokes_the_tokens_it_gave()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);
        var (_, tokens) = await ExchangeAsync(host, code, verifier);
        var access = tokens.GetProperty("access_token").GetString()!;
        Assert.NotNull(await host.Server.ValidateAccessTokenAsync(access, McpResource, Ct));

        var (status, body) = await ExchangeAsync(host, code, verifier);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
        Assert.Null(await host.Server.ValidateAccessTokenAsync(access, McpResource, Ct));
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host, tokens.GetProperty("refresh_token").GetString()!)).Status);
    }

    [Fact]
    public async Task A_code_expires_after_60_seconds()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);

        host.Time.Advance(TimeSpan.FromSeconds(61));

        var (status, body) = await ExchangeAsync(host, code, verifier);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_reused_rotated_refresh_token_revokes_the_family()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);
        var (_, first) = await ExchangeAsync(host, code, verifier);
        var oldRefresh = first.GetProperty("refresh_token").GetString()!;
        var (_, second) = await RefreshAsync(host, oldRefresh);
        var newAccess = second.GetProperty("access_token").GetString()!;
        var newRefresh = second.GetProperty("refresh_token").GetString()!;

        // After the grace period (a retry of a lost response would be inside it).
        host.Time.Advance(LocalMcp.Core.Clients.OAuth.OAuthGrantStore.RefreshGracePeriod);
        var (status, body) = await RefreshAsync(host, oldRefresh);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
        Assert.Null(await host.Server.ValidateAccessTokenAsync(newAccess, McpResource, Ct));
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host, newRefresh)).Status);
        Assert.Contains(host.Log.Lines, l => l.Contains("rotated refresh token was presented again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_revoked_client_is_refused_everywhere_and_its_session_is_told()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);
        var (_, tokens) = await ExchangeAsync(host, code, verifier);
        var client = Assert.Single(await host.Store.ListAsync(Ct));
        var changes = 0;
        host.Store.Changed += (_, _) => changes++;

        await host.Store.RevokeAsync(client.Id, Ct);

        Assert.Equal(1, changes);
        Assert.Null(await host.Server.ValidateAccessTokenAsync(tokens.GetProperty("access_token").GetString()!, McpResource, Ct));
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host, tokens.GetProperty("refresh_token").GetString()!)).Status);
        Assert.Equal(ClientPolicy.RemoteDefault, host.Policies.Get(client.Id));
    }

    [Fact]
    public async Task An_access_token_expires_after_an_hour()
    {
        await using var host = await StartAsync();
        var (code, verifier) = await AuthorizeChatGptAsync(host);
        var (_, tokens) = await ExchangeAsync(host, code, verifier);

        host.Time.Advance(TimeSpan.FromHours(1));

        Assert.Null(await host.Server.ValidateAccessTokenAsync(tokens.GetProperty("access_token").GetString()!, McpResource, Ct));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(host, tokens.GetProperty("refresh_token").GetString()!)).Status);
    }

    [Theory]
    [InlineData("""{"redirect_uris":["https://evil.example/cb"],"token_endpoint_auth_method":"none"}""", "invalid_redirect_uri")]
    [InlineData("""{"redirect_uris":["https://claude.ai/cb","http://localhost:3118/callback"]}""", "invalid_redirect_uri")]
    [InlineData("""{"redirect_uris":[]}""", "invalid_redirect_uri")]
    [InlineData("""{"client_name":"x"}""", "invalid_redirect_uri")]
    [InlineData("""{"redirect_uris":["https://claude.ai/cb"],"token_endpoint_auth_method":"private_key_jwt"}""", "invalid_client_metadata")]
    [InlineData("""{"redirect_uris":["https://claude.ai/cb"],"grant_types":["client_credentials"]}""", "invalid_client_metadata")]
    [InlineData("""{"redirect_uris":["https://claude.ai/cb"],"grant_types":["implicit","authorization_code"]}""", "invalid_client_metadata")]
    [InlineData("""{"redirect_uris":["https://claude.ai/cb"],"response_types":["token"]}""", "invalid_client_metadata")]
    [InlineData("""not json""", "invalid_client_metadata")]
    [InlineData("""[1,2]""", "invalid_client_metadata")]
    public async Task Registration_refuses_bad_metadata(string json, string error)
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        var (status, body) = await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(error, body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Registration_is_rate_limited_and_needs_json()
    {
        await using var host = await StartAsync(new OAuthServerOptions { RegistrationsPerMinute = 2 });
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        const string json = """{"redirect_uris":["https://claude.ai/api/mcp/auth_callback"],"token_endpoint_auth_method":"none"}""";

        using (var form = await host.Http.PostAsync(OAuthAuthorizationServer.RegisterPath, new StringContent(json, Encoding.UTF8, "application/x-www-form-urlencoded"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, form.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Created, (await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, json)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, json)).Status);
        host.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Created, (await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, json)).Status);
    }

    [Fact]
    public async Task The_token_endpoint_refuses_odd_requests()
    {
        await using var host = await StartAsync();

        using (var json = await host.Http.PostAsync(OAuthAuthorizationServer.TokenPath, new StringContent("{}", Encoding.UTF8, "application/json"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, json.StatusCode);
        }

        using (var big = await host.Http.PostAsync(OAuthAuthorizationServer.TokenPath, new FormUrlEncodedContent([P("grant_type", "refresh_token"), P("x", new string('a', 20_000))]), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, big.StatusCode);
        }

        var (status, body) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "client_credentials"), P("client_id", ChatGptClientId)]);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("unsupported_grant_type", body.GetProperty("error").GetString());

        (status, body) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", "x")]);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("invalid_client", body.GetProperty("error").GetString());

        // A metadata-document client is public: a secret is refused rather than ignored.
        (status, _) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", "x"), P("client_id", ChatGptClientId), P("client_secret", "s")]);
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        using var repeated = new HttpRequestMessage(HttpMethod.Post, OAuthAuthorizationServer.TokenPath)
        {
            Content = new StringContent("grant_type=refresh_token&grant_type=authorization_code&client_id=x", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        using var repeatedResponse = await host.Http.SendAsync(repeated, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, repeatedResponse.StatusCode);
    }

    [Fact]
    public async Task Without_a_public_url_nothing_is_served()
    {
        await using var host = await StartAsync();
        await host.Settings.SaveAsync(new RemoteAccessOptions(), Ct);
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        using var metadata = await host.Http.GetAsync(OAuthAuthorizationServer.MetadataPath, Ct);
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.OpenAuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, Pkce().Challenge))).Status);
    }

    [Fact]
    public async Task Tokens_codes_verifiers_and_secrets_never_reach_the_log()
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var (_, registration) = await host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, """{"client_name":"Copilot","redirect_uris":["https://chatgpt.com/connector/oauth/cb1"],"token_endpoint_auth_method":"client_secret_post"}""");
        var clientId = registration.GetProperty("client_id").GetString()!;
        var secret = registration.GetProperty("client_secret").GetString()!;
        var (verifier, challenge) = Pkce();
        var code = QueryOf(await host.AuthorizeAsync(AuthorizeQuery(clientId, "https://chatgpt.com/connector/oauth/cb1", challenge)))["code"];
        var (_, tokens) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "authorization_code"), P("code", code), P("code_verifier", verifier), P("client_id", clientId), P("client_secret", secret)]);
        var refresh = tokens.GetProperty("refresh_token").GetString()!;
        var (_, refreshed) = await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", refresh), P("client_id", clientId), P("client_secret", secret)]);
        await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", refresh), P("client_id", clientId), P("client_secret", secret)]);
        await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "authorization_code"), P("code", code), P("code_verifier", verifier), P("client_id", clientId), P("client_secret", secret)]);
        await host.PostFormAsync(OAuthAuthorizationServer.TokenPath, [P("grant_type", "refresh_token"), P("refresh_token", "x"), P("client_id", clientId), P("client_secret", secret + "x")]);

        string[] secrets = [secret, code, verifier, challenge, refresh, tokens.GetProperty("access_token").GetString()!, refreshed.GetProperty("access_token").GetString()!, refreshed.GetProperty("refresh_token").GetString()!];
        Assert.NotEmpty(host.Log.Lines);
        foreach (var line in host.Log.Lines)
        {
            foreach (var value in secrets)
            {
                Assert.DoesNotContain(value, line, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Basic_credentials_are_form_decoded()
    {
        var header = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("my%20client:p%3Ass+word"));
        Assert.True(OAuthAuthorizationServer.TryReadBasic(header, out var id, out var secret));
        Assert.Equal("my client", id);
        Assert.Equal("p:ss word", secret);
        Assert.False(OAuthAuthorizationServer.TryReadBasic("Basic !!!", out _, out _));
        Assert.False(OAuthAuthorizationServer.TryReadBasic("Bearer abc", out _, out _));
        Assert.False(OAuthAuthorizationServer.TryReadBasic("Basic " + Convert.ToBase64String("nocolon"u8.ToArray()), out _, out _));
    }

    [Fact]
    public void Redirect_parameters_keep_an_existing_query_and_are_escaped()
    {
        Assert.Equal(
            "https://claude.ai/cb?a=1&code=x%26y&iss=https%3A%2F%2Fh%2F",
            OAuthAuthorizationServer.AppendQuery("https://claude.ai/cb?a=1", [("code", "x&y"), ("state", null), ("iss", "https://h/")]));
    }
}
