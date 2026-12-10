using System.Net;
using System.Text.Json;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Remote.OAuth;
using static LocalMcp.Server.Tests.Transport.Remote.OAuth.OAuthTestHost;

namespace LocalMcp.Server.Tests.Transport.Remote.OAuth;

/// <summary>
/// PLAN 7e through the endpoints: extra redirect hosts (Microsoft's choices and the user's own)
/// are accepted at registration and authorization only while they are on the current list, and
/// a refresh retried with the previous token inside the grace period gets new tokens.
/// </summary>
public sealed class OAuthRedirectHostsAndGraceTests
{
    private const string TeamsRedirect = "https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect";
    private const string ConnectorRedirect = "https://global.consent.azure-apim.net/redirect/sample-local-mcp-5f98284236d845b802";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Uri McpResource = new(Resource);

    private static async Task<OAuthTestHost> StartAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The grant store uses DPAPI.");
        var host = await OAuthTestHost.StartAsync();
        host.Consent.Decision = new ConsentDecision(true, "copilot", new ClientPolicy { AllowedProfiles = ["sales"] });
        return host;
    }

    private static KeyValuePair<string, string> P(string name, string value) => new(name, value);

    private static Task SetExtraHostsAsync(OAuthTestHost host, params string[] hosts) =>
        host.Settings.SaveAsync(host.Settings.Current with { ExtraRedirectHosts = hosts }, Ct);

    private static Task<(HttpStatusCode Status, JsonElement Body)> RegisterConfidentialAsync(OAuthTestHost host, string redirect) =>
        host.PostJsonAsync(OAuthAuthorizationServer.RegisterPath, $$"""{"client_name":"Copilot","redirect_uris":["{{redirect}}"],"token_endpoint_auth_method":"client_secret_post"}""");

    private static Task<(HttpStatusCode Status, JsonElement Body)> ExchangeAsync(OAuthTestHost host, string code, string verifier, string clientId, string redirect, string? secret = null)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            P("grant_type", "authorization_code"),
            P("code", code),
            P("redirect_uri", redirect),
            P("client_id", clientId),
            P("code_verifier", verifier),
            P("resource", Resource),
        };
        if (secret is not null)
        {
            form.Add(P("client_secret", secret));
        }

        return host.PostFormAsync(OAuthAuthorizationServer.TokenPath, form);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> RefreshAsync(OAuthTestHost host, string refreshToken, string clientId = ChatGptClientId, string? secret = null)
    {
        var form = new List<KeyValuePair<string, string>> { P("grant_type", "refresh_token"), P("refresh_token", refreshToken), P("client_id", clientId), P("resource", Resource) };
        if (secret is not null)
        {
            form.Add(P("client_secret", secret));
        }

        return host.PostFormAsync(OAuthAuthorizationServer.TokenPath, form);
    }

    [Fact]
    public async Task A_microsoft_365_client_registers_and_connects_only_while_its_host_is_turned_on()
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));

        // Off by default: refused, and the error lists the hosts that are allowed.
        var (refused, refusal) = await RegisterConfidentialAsync(host, TeamsRedirect);
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal("invalid_redirect_uri", refusal.GetProperty("error").GetString());
        Assert.Contains("(chatgpt.com, claude.ai, claude.com)", refusal.GetProperty("error_description").GetString(), StringComparison.Ordinal);

        await SetExtraHostsAsync(host, "teams.microsoft.com");
        var (status, registration) = await RegisterConfidentialAsync(host, TeamsRedirect);
        Assert.Equal(HttpStatusCode.Created, status);
        var clientId = registration.GetProperty("client_id").GetString()!;
        var secret = registration.GetProperty("client_secret").GetString()!;

        var (verifier, challenge) = Pkce();
        var redirect = await host.AuthorizeAsync(AuthorizeQuery(clientId, TeamsRedirect, challenge));
        Assert.StartsWith(TeamsRedirect + "?", redirect.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal("teams.microsoft.com", Assert.Single(host.Consent.Requests).RedirectHost);
        var (tokenStatus, tokens) = await ExchangeAsync(host, QueryOf(redirect)["code"], verifier, clientId, TeamsRedirect, secret);
        Assert.Equal(HttpStatusCode.OK, tokenStatus);
        Assert.Equal("copilot", (await host.Server.ValidateAccessTokenAsync(tokens.GetProperty("access_token").GetString()!, McpResource, Ct))?.Label);
        Assert.Equal("teams.microsoft.com", Assert.Single(await host.Store.ListAsync(Ct)).RedirectHost);

        // Turned off: its next authorization is refused with a page (no redirect), listing only the built-in hosts.
        await SetExtraHostsAsync(host);
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(clientId, TeamsRedirect, Pkce().Challenge));
        Assert.Equal(HttpStatusCode.BadRequest, page.Status);
        Assert.Null(page.Location);
        Assert.Contains("chatgpt.com, claude.ai, claude.com)", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("teams.microsoft.com,", page.Html, StringComparison.Ordinal);
        Assert.Single(host.Consent.Requests);

        // The grant it already has is not ended by the list; the user revokes the client for that.
        var (refreshStatus, _) = await RefreshAsync(host, tokens.GetProperty("refresh_token").GetString()!, clientId, secret);
        Assert.Equal(HttpStatusCode.OK, refreshStatus);
    }

    [Fact]
    public async Task A_copilot_studio_connector_with_its_per_connector_redirect_registers_while_its_host_is_on()
    {
        await using var host = await StartAsync();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        await SetExtraHostsAsync(host, "global.consent.azure-apim.net");

        var (status, registration) = await RegisterConfidentialAsync(host, ConnectorRedirect);
        Assert.Equal(HttpStatusCode.Created, status);
        var (_, challenge) = Pkce();

        // A user host was added next to it; its error lists both.
        await SetExtraHostsAsync(host, "global.consent.azure-apim.net", "login.example.com");
        var (refused, refusal) = await RegisterConfidentialAsync(host, "https://evil.example/cb");
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Contains("(chatgpt.com, claude.ai, claude.com, global.consent.azure-apim.net, login.example.com)", refusal.GetProperty("error_description").GetString(), StringComparison.Ordinal);

        var page = await host.OpenAuthorizeAsync(AuthorizeQuery(registration.GetProperty("client_id").GetString()!, ConnectorRedirect, challenge));
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("global.consent.azure-apim.net", page.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_metadata_document_client_on_an_own_host_authorizes_only_while_the_host_is_listed()
    {
        await using var host = await StartAsync();
        const string id = "https://login.example.com/oauth/client.json";
        const string redirect = "https://login.example.com/oauth/callback";
        host.Metadata.Serve(id, $$"""{"client_id":"{{id}}","client_name":"Own agent","redirect_uris":["{{redirect}}"]}""");
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var (verifier, challenge) = Pkce();

        var before = await host.OpenAuthorizeAsync(AuthorizeQuery(id, redirect, challenge));
        Assert.Equal(HttpStatusCode.BadRequest, before.Status);
        Assert.Null(before.Location);

        await SetExtraHostsAsync(host, "login.example.com");
        var back = await host.AuthorizeAsync(AuthorizeQuery(id, redirect, challenge));
        Assert.StartsWith(redirect + "?", back.AbsoluteUri, StringComparison.Ordinal);
        var (tokenStatus, _) = await ExchangeAsync(host, QueryOf(back)["code"], verifier, id, redirect);
        Assert.Equal(HttpStatusCode.OK, tokenStatus);

        // A subdomain is not the listed host.
        const string subId = "https://login.example.com/oauth/sub.json";
        host.Metadata.Serve(subId, $$"""{"client_id":"{{subId}}","redirect_uris":["https://eu.login.example.com/cb"]}""");
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.OpenAuthorizeAsync(AuthorizeQuery(subId, "https://eu.login.example.com/cb", Pkce().Challenge))).Status);
    }

    [Fact]
    public void Registration_parsing_checks_the_list_it_is_given()
    {
        var body = System.Text.Encoding.UTF8.GetBytes($$"""{"redirect_uris":["{{TeamsRedirect}}"]}""");
        Assert.Equal("invalid_redirect_uri", OAuthAuthorizationServer.ParseRegistration(body, []).Error?.Code);
        Assert.Null(OAuthAuthorizationServer.ParseRegistration(body, ["teams.microsoft.com"]).Error);
        Assert.Null(OAuthAuthorizationServer.ParseRegistration(System.Text.Encoding.UTF8.GetBytes("""{"redirect_uris":["https://claude.ai/api/mcp/auth_callback"]}"""), []).Error);
    }

    [Fact]
    public async Task A_refresh_retried_with_the_previous_token_inside_the_grace_period_gets_new_tokens()
    {
        await using var host = await StartAsync();
        host.Consent.Decision = new ConsentDecision(true, "chatgpt", new ClientPolicy());
        var (verifier, challenge) = Pkce();
        host.Pairing.Open(TimeSpan.FromMinutes(10));
        var redirect = await host.AuthorizeAsync(AuthorizeQuery(ChatGptClientId, ChatGptRedirect, challenge));
        var (_, first) = await ExchangeAsync(host, QueryOf(redirect)["code"], verifier, ChatGptClientId, ChatGptRedirect);
        var firstRefresh = first.GetProperty("refresh_token").GetString()!;

        // The response to this refresh is lost on the way to the client.
        var (_, lost) = await RefreshAsync(host, firstRefresh);
        host.Time.Advance(TimeSpan.FromSeconds(45));

        var (status, retried) = await RefreshAsync(host, firstRefresh);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotNull(await host.Server.ValidateAccessTokenAsync(retried.GetProperty("access_token").GetString()!, McpResource, Ct));
        Assert.Null(await host.Server.ValidateAccessTokenAsync(lost.GetProperty("access_token").GetString()!, McpResource, Ct));
        Assert.Contains(host.Log.Lines, l => l.Contains("within the grace period", StringComparison.Ordinal));

        // Once only: the same token a third time revokes the grant.
        var (again, body) = await RefreshAsync(host, firstRefresh);
        Assert.Equal(HttpStatusCode.BadRequest, again);
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
        Assert.Null(await host.Server.ValidateAccessTokenAsync(retried.GetProperty("access_token").GetString()!, McpResource, Ct));
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(host, retried.GetProperty("refresh_token").GetString()!)).Status);
        Assert.Equal(TimeSpan.FromMinutes(2), OAuthGrantStore.RefreshGracePeriod);
    }
}
