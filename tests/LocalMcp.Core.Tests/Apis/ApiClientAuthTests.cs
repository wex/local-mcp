using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>Each <see cref="ApiAuthKind"/>, including client credentials with its token cache.</summary>
public sealed class ApiClientAuthTests
{
    private const string TokenUrl = "https://login.example.com/oauth/token";

    private static CancellationToken Ct => ApiKit.Ct;

    private static ApiSource With(ApiAuth auth) => ApiKit.Rest(configure: s => s with { Auth = auth });

    [Fact]
    public async Task None_sends_no_credentials_and_needs_no_secret()
    {
        using var kit = new ApiKit();
        await kit.GetAsync(ApiKit.Rest(), "x");
        Assert.False(kit.Handler.Seen.Single().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Api_key_in_a_header()
    {
        using var kit = new ApiKit();
        var source = With(new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" });
        await kit.Secrets.SetAsync(source.Id, "key-0001", Ct);
        await kit.GetAsync(source, "x");
        Assert.Equal("key-0001", kit.Handler.Seen.Single().Headers["X-Api-Key"]);
    }

    [Fact]
    public async Task Api_key_in_authorization_header_for_token_schemes()
    {
        using var kit = new ApiKit();
        var source = With(new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "Authorization" });
        await kit.Secrets.SetAsync(source.Id, "Token abc-123", Ct);
        await kit.GetAsync(source, "x");
        Assert.Equal("Token abc-123", kit.Handler.Seen.Single().Headers["Authorization"]);
    }

    [Fact]
    public async Task Api_key_in_the_query_is_encoded_and_added_last()
    {
        using var kit = new ApiKit();
        var source = With(new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "api_key" });
        await kit.Secrets.SetAsync(source.Id, "k&y=1 2", Ct);
        await kit.GetAsync(source, "x", query: [new("page", "1")]);
        Assert.Equal("https://api.example.com/v1/x?page=1&api_key=k%26y%3D1%202", kit.Handler.Seen.Single().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Bearer_token()
    {
        using var kit = new ApiKit();
        var source = With(new ApiAuth { Kind = ApiAuthKind.Bearer });
        await kit.Secrets.SetAsync(source.Id, "tok-xyz-1", Ct);
        await kit.GetAsync(source, "x");
        Assert.Equal("Bearer tok-xyz-1", kit.Handler.Seen.Single().Headers["Authorization"]);
    }

    [Fact]
    public async Task Basic_with_user_name_and_password()
    {
        using var kit = new ApiKit();
        var source = With(new ApiAuth { Kind = ApiAuthKind.Basic, UserName = "ännä" });
        await kit.Secrets.SetAsync(source.Id, "pä:ss", Ct);
        await kit.GetAsync(source, "x");
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ännä:pä:ss")), kit.Handler.Seen.Single().Headers["Authorization"]);
    }

    [Fact]
    public async Task Echoed_basic_credentials_are_redacted()
    {
        using var kit = new ApiKit(r => Http.Json(new JsonObject { ["authorization"] = r.Headers["Authorization"] }));
        var source = With(new ApiAuth { Kind = ApiAuthKind.Basic, UserName = "user" });
        await kit.Secrets.SetAsync(source.Id, "hunter22", Ct);
        var result = await kit.GetAsync(source, "x");
        Assert.Equal("Basic [redacted]", (string?)result.Json!["authorization"]);
    }

    [Theory]
    [InlineData(ApiAuthKind.ApiKeyHeader, "API key")]
    [InlineData(ApiAuthKind.ApiKeyQuery, "API key")]
    [InlineData(ApiAuthKind.Bearer, "token")]
    [InlineData(ApiAuthKind.Basic, "password")]
    [InlineData(ApiAuthKind.ClientCredentials, "client secret")]
    public async Task A_missing_secret_fails_to_connect_with_a_clear_message(ApiAuthKind kind, string what)
    {
        using var kit = new ApiKit();
        var source = With(new ApiAuth { Kind = kind, Name = "key", UserName = "u", TokenUrl = TokenUrl });
        var e = await Expect.FailsAsync(() => kit.GetAsync(source, "x"), ErrorCode.ConnectionFailed);
        Assert.Equal($"The API 'shop' has no saved {what}. Enter it on the APIs page.", e.Message);
        Assert.Empty(kit.Handler.Seen);
    }

    [Fact]
    public async Task The_missing_secret_message_is_in_finnish_for_the_ui()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("fi-FI");
        try
        {
            using var kit = new ApiKit();
            var source = With(new ApiAuth { Kind = ApiAuthKind.Bearer });
            var e = await Expect.FailsAsync(() => kit.GetAsync(source, "x"), ErrorCode.ConnectionFailed);
            Assert.Equal("Rajapinnalle 'shop' ei ole tallennettu tietoa: tunnus. Anna se Rajapinnat-sivulla.", CoreText.ForUser(e));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }

    /// <summary>A token endpoint and an API that wants its tokens; counts token requests.</summary>
    private sealed class OAuthServer
    {
        public int TokenRequests { get; private set; }

        public List<SeenRequest> TokenCalls { get; } = [];

        public int ExpiresIn { get; set; } = 3600;

        /// <summary>Tokens the API accepts; a token request adds a new one.</summary>
        public HashSet<string> Valid { get; } = [];

        public bool WantsBasic { get; set; }

        public HttpResponseMessage Respond(SeenRequest r)
        {
            if (r.Uri.AbsoluteUri == TokenUrl)
            {
                TokenCalls.Add(r);
                var form = ApiUrls.ParseQuery(r.Body ?? string.Empty).ToDictionary(p => p.Key, p => p.Value);
                var byBasic = r.Headers.TryGetValue("Authorization", out var auth) && auth.StartsWith("Basic ", StringComparison.Ordinal)
                    && Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..])).Split(':') is [var id, var secret]
                    && Uri.UnescapeDataString(id) == "client-1" && Uri.UnescapeDataString(secret) == "s3cret+plus";
                var byBody = form.GetValueOrDefault("client_id") == "client-1" && form.GetValueOrDefault("client_secret") == "s3cret+plus";
                if (form.GetValueOrDefault("grant_type") != "client_credentials" || (WantsBasic ? !byBasic : !(byBody || byBasic)))
                {
                    return Http.Json("{\"error\":\"invalid_client\",\"error_description\":\"bad client s3cret+plus\"}", HttpStatusCode.Unauthorized);
                }

                TokenRequests++;
                var token = $"access-{TokenRequests}-zzzz";
                Valid.Add(token);
                return Http.Json(new JsonObject { ["access_token"] = token, ["token_type"] = "Bearer", ["expires_in"] = ExpiresIn });
            }

            var bearer = r.Headers.GetValueOrDefault("Authorization")?.Replace("Bearer ", string.Empty, StringComparison.Ordinal);
            return bearer is not null && Valid.Contains(bearer)
                ? Http.Json(new JsonObject { ["token"] = bearer })
                : Http.Status(HttpStatusCode.Unauthorized);
        }
    }

    private static async Task<(ApiKit Kit, ApiSource Source, OAuthServer Server)> ClientCredentialsAsync(string? scope = "read", string? audience = "https://api.example.com")
    {
        var server = new OAuthServer();
        var kit = new ApiKit(server.Respond);
        var source = With(new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "client-1", TokenUrl = TokenUrl, Scope = scope, Audience = audience });
        await kit.Secrets.SetAsync(source.Id, "s3cret+plus", Ct);
        return (kit, source, server);
    }

    [Fact]
    public async Task Client_credentials_get_a_token_with_scope_and_audience_and_cache_it()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;

        var first = await kit.GetAsync(source, "x");
        var second = await kit.GetAsync(source, "y");

        Assert.Equal(1, server.TokenRequests);
        var form = ApiUrls.ParseQuery(server.TokenCalls[0].Body!).ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("read", form["scope"]);
        Assert.Equal("https://api.example.com", form["audience"]);
        Assert.Equal("client-1", form["client_id"]);
        Assert.Equal("POST", server.TokenCalls[0].Method);

        // The token itself is redacted when the API echoes it.
        Assert.Equal("[redacted]", (string?)first.Json!["token"]);
        Assert.Equal("[redacted]", (string?)second.Json!["token"]);
        Assert.Equal("Bearer access-1-zzzz", kit.Handler.Seen[^1].Headers["Authorization"]);
    }

    [Fact]
    public async Task A_token_is_renewed_a_minute_before_it_expires()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;

        await kit.GetAsync(source, "x");
        kit.Time.Advance(TimeSpan.FromSeconds(3600 - 61));
        await kit.GetAsync(source, "x");
        Assert.Equal(1, server.TokenRequests);

        kit.Time.Advance(TimeSpan.FromSeconds(2));
        await kit.GetAsync(source, "x");
        Assert.Equal(2, server.TokenRequests);
        Assert.Equal("Bearer access-2-zzzz", kit.Handler.Seen[^1].Headers["Authorization"]);
    }

    [Fact]
    public async Task A_short_lived_token_is_kept_for_half_its_life()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;
        server.ExpiresIn = 40;

        await kit.GetAsync(source, "x");
        kit.Time.Advance(TimeSpan.FromSeconds(19));
        await kit.GetAsync(source, "x");
        Assert.Equal(1, server.TokenRequests);
        kit.Time.Advance(TimeSpan.FromSeconds(2));
        await kit.GetAsync(source, "x");
        Assert.Equal(2, server.TokenRequests);
    }

    [Fact]
    public async Task A_401_drops_the_token_and_retries_once_with_a_new_one()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;

        await kit.GetAsync(source, "x");
        server.Valid.Clear(); // The API revoked the token.

        var result = await kit.GetAsync(source, "x");

        Assert.Equal(200, result.Status);
        Assert.Equal(2, server.TokenRequests);
    }

    [Fact]
    public async Task A_second_401_is_returned()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;
        kit.Handler.Respond = (r, _) => Task.FromResult(r.Uri.AbsoluteUri == TokenUrl ? server.Respond(r) : Http.Status(HttpStatusCode.Unauthorized));

        var result = await kit.GetAsync(source, "x");

        Assert.Equal(401, result.Status);
        Assert.Equal(2, server.TokenRequests);
        Assert.Equal(4, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task Changing_the_secret_or_settings_gets_a_new_token()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;

        await kit.GetAsync(source, "x");
        await kit.GetAsync(source with { Auth = source.Auth with { Scope = "write" } }, "x");
        Assert.Equal(2, server.TokenRequests);
    }

    [Fact]
    public async Task Client_credentials_fall_back_to_http_basic_and_remember_it()
    {
        var (kit, source, server) = await ClientCredentialsAsync(scope: null, audience: null);
        using var _ = kit;
        server.WantsBasic = true;

        await kit.GetAsync(source, "x");
        Assert.Equal(2, server.TokenCalls.Count);
        Assert.Contains("client_secret", server.TokenCalls[0].Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("client_secret", server.TokenCalls[1].Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("scope", server.TokenCalls[1].Body!, StringComparison.Ordinal);

        server.Valid.Clear();
        await kit.GetAsync(source, "x");
        Assert.Equal(3, server.TokenCalls.Count);
        Assert.StartsWith("Basic ", server.TokenCalls[2].Headers["Authorization"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_token_request_fails_to_connect_without_the_secret()
    {
        var (kit, source, _) = await ClientCredentialsAsync();
        using var __ = kit;
        await kit.Secrets.SetAsync(source.Id, "wrong-secret", Ct);

        var e = await Expect.FailsAsync(() => kit.GetAsync(source, "x"), ErrorCode.ConnectionFailed);

        Assert.Contains("refused the client credentials (HTTP 401: invalid_client: bad client", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-secret", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"token_type\":\"Bearer\"}", "did not return an access token")]
    [InlineData("{\"access_token\":\"\"}", "did not return an access token")]
    [InlineData("not json", "did not return an access token")]
    [InlineData("{\"access_token\":\"abc\",\"token_type\":\"mac\"}", "of type 'mac'")]
    public async Task An_unusable_token_answer_fails_to_connect(string body, string expected)
    {
        using var kit = new ApiKit(r => r.Uri.AbsoluteUri == TokenUrl ? Http.Json(body) : Http.Json("{}"));
        var source = With(new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "c", TokenUrl = TokenUrl });
        await kit.Secrets.SetAsync(source.Id, "secret-1", Ct);
        var e = await Expect.FailsAsync(() => kit.GetAsync(source, "x"), ErrorCode.ConnectionFailed);
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_calls_share_one_token_request()
    {
        var (kit, source, server) = await ClientCredentialsAsync();
        using var _ = kit;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => kit.GetAsync(source, "x")));
        Assert.Equal(1, server.TokenRequests);
    }
}
