using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>
/// <see cref="ApiCallOptions.SecretOverride"/> (PLAN 7i): used instead of the stored secret for
/// every authentication kind, never reading the store, redacted like a stored secret, and kept
/// out of the shared token and description caches.
/// </summary>
public sealed class ApiSecretOverrideTests
{
    private const string TokenUrl = "https://login.example.com/oauth/token";
    private const string Stored = "stored-secret-0001";
    private const string Typed = "typed-secret-0002";

    private static CancellationToken Ct => ApiKit.Ct;

    private static ApiCallOptions Override(string? secret = Typed) => ApiKit.Options() with { SecretOverride = secret };

    /// <summary>A client over a counting store and a handler that echoes what it was sent.</summary>
    private sealed class Kit : IDisposable
    {
        public Kit(Func<SeenRequest, HttpResponseMessage>? respond = null)
        {
            Handler = new ScriptedHandler(respond ?? Echo);
            Client = new ApiClient(Store, Time, Handler);
        }

        public CountingSecretStore Store { get; } = new();

        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));

        public ScriptedHandler Handler { get; }

        public ApiClient Client { get; }

        public static HttpResponseMessage Echo(SeenRequest r) => Http.Json(new JsonObject
        {
            ["url"] = r.Uri.AbsoluteUri,
            ["authorization"] = r.Headers.GetValueOrDefault("Authorization"),
            ["key"] = r.Headers.GetValueOrDefault("X-Api-Key"),
            ["note"] = $"you sent {Typed} and {Uri.EscapeDataString(Typed)}",
        });

        public void Dispose() => Client.Dispose();
    }

    private static ApiSource With(ApiAuthKind kind) => ApiKit.Rest(configure: s => s with
    {
        Auth = new ApiAuth { Kind = kind, Name = kind == ApiAuthKind.ApiKeyQuery ? "api_key" : "X-Api-Key", UserName = "user-1" },
    });

    [Theory]
    [InlineData(ApiAuthKind.ApiKeyHeader)]
    [InlineData(ApiAuthKind.ApiKeyQuery)]
    [InlineData(ApiAuthKind.Bearer)]
    [InlineData(ApiAuthKind.Basic)]
    public async Task The_override_is_sent_instead_of_the_stored_secret_which_is_not_read(ApiAuthKind kind)
    {
        using var kit = new Kit();
        var source = With(kind);
        await kit.Store.SetAsync(source.Id, SecretKind.Password, Stored, Ct);
        kit.Store.FailReads = true;

        var result = await kit.Client.SendAsync(source, new ApiRequest("GET", "x"), Override(), Ct);

        var seen = kit.Handler.Seen.Single();
        switch (kind)
        {
            case ApiAuthKind.ApiKeyHeader:
                Assert.Equal(Typed, seen.Headers["X-Api-Key"]);
                break;
            case ApiAuthKind.ApiKeyQuery:
                Assert.Equal($"https://api.example.com/v1/x?api_key={Typed}", seen.Uri.AbsoluteUri);
                break;
            case ApiAuthKind.Bearer:
                Assert.Equal("Bearer " + Typed, seen.Headers["Authorization"]);
                break;
            default:
                Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user-1:" + Typed)), seen.Headers["Authorization"]);
                break;
        }

        Assert.Equal(0, kit.Store.Reads);
        Assert.DoesNotContain(Stored, string.Join(" ", seen.Headers.Values) + seen.Uri, StringComparison.Ordinal);

        // The API repeats the typed secret: it is redacted like a stored one, in every form.
        var json = result.Json!.ToJsonString();
        Assert.DoesNotContain(Typed, json, StringComparison.Ordinal);
        Assert.Equal("you sent [redacted] and [redacted]", (string?)result.Json!["note"]);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("user-1:" + Typed)), json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_override_the_stored_secret_is_read_and_used()
    {
        using var kit = new Kit();
        var source = With(ApiAuthKind.Bearer);
        await kit.Store.SetAsync(source.Id, SecretKind.Password, Stored, Ct);

        await kit.Client.SendAsync(source, new ApiRequest("GET", "x"), ApiKit.Options(), Ct);

        Assert.Equal("Bearer " + Stored, kit.Handler.Seen.Single().Headers["Authorization"]);
        Assert.Equal(1, kit.Store.Reads);
    }

    [Fact]
    public async Task An_empty_override_is_a_missing_secret_and_the_store_is_not_read()
    {
        using var kit = new Kit();
        var source = With(ApiAuthKind.Bearer);
        await kit.Store.SetAsync(source.Id, SecretKind.Password, Stored, Ct);
        kit.Store.FailReads = true;

        var e = await Expect.FailsAsync(() => kit.Client.SendAsync(source, new ApiRequest("GET", "x"), Override(string.Empty), Ct), ErrorCode.ConnectionFailed);

        Assert.Contains("has no saved token", e.Message, StringComparison.Ordinal);
        Assert.Empty(kit.Handler.Seen);
    }

    [Fact]
    public async Task An_override_on_an_api_without_authentication_changes_nothing()
    {
        using var kit = new Kit();
        kit.Store.FailReads = true;
        await kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("GET", "x"), Override(), Ct);
        Assert.False(kit.Handler.Seen.Single().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Graphql_calls_use_the_override_too()
    {
        using var kit = new Kit();
        var source = ApiKit.GraphQl(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } });
        kit.Store.FailReads = true;

        var result = await kit.Client.GraphQlAsync(source, new GraphQlRequest("{ a }"), Override(), Ct);

        Assert.Equal("Bearer " + Typed, kit.Handler.Seen.Single().Headers["Authorization"]);
        Assert.Equal("Bearer [redacted]", (string?)result.Json!["authorization"]);
    }

    /// <summary>A token endpoint that accepts two client secrets and an API that wants its tokens.</summary>
    private sealed class OAuthServer
    {
        public List<string> SecretsSeen { get; } = [];

        public Dictionary<string, string> IssuedFor { get; } = [];

        public HttpResponseMessage Respond(SeenRequest r)
        {
            if (r.Uri.AbsoluteUri == TokenUrl)
            {
                var form = ApiUrls.ParseQuery(r.Body ?? string.Empty).ToDictionary(p => p.Key, p => p.Value);
                var secret = form.GetValueOrDefault("client_secret")
                    ?? (r.Headers.TryGetValue("Authorization", out var basic) && basic.StartsWith("Basic ", StringComparison.Ordinal)
                        ? Uri.UnescapeDataString(Encoding.UTF8.GetString(Convert.FromBase64String(basic[6..])).Split(':')[1])
                        : string.Empty);
                SecretsSeen.Add(secret);
                if (secret is not (Stored or Typed) || form.GetValueOrDefault("client_id") != "client-1")
                {
                    return Http.Json($"{{\"error\":\"invalid_client\",\"error_description\":\"unknown secret {secret}\"}}", HttpStatusCode.BadRequest);
                }

                var token = $"access-{IssuedFor.Count + 1}-{(secret == Typed ? "typed" : "stored")}";
                IssuedFor[token] = secret;
                return Http.Json(new JsonObject { ["access_token"] = token, ["token_type"] = "Bearer", ["expires_in"] = 3600 });
            }

            var bearer = r.Headers.GetValueOrDefault("Authorization")?.Replace("Bearer ", string.Empty, StringComparison.Ordinal);
            return bearer is not null && IssuedFor.TryGetValue(bearer, out var owner)
                ? Http.Json(new JsonObject { ["token"] = bearer, ["for"] = owner })
                : Http.Status(HttpStatusCode.Unauthorized);
        }
    }

    private static ApiSource ClientCredentials() => ApiKit.Rest(configure: s => s with
    {
        Auth = new ApiAuth { Kind = ApiAuthKind.ClientCredentials, UserName = "client-1", TokenUrl = TokenUrl, Scope = "read" },
    });

    private static string Sent(ScriptedHandler handler) => handler.Seen[^1].Headers["Authorization"];

    [Fact]
    public async Task Client_credentials_get_a_token_with_the_override_which_never_enters_the_shared_cache()
    {
        var server = new OAuthServer();
        using var kit = new Kit(server.Respond);
        var source = ClientCredentials();
        await kit.Store.SetAsync(source.Id, SecretKind.Password, Stored, Ct);
        var get = new ApiRequest("GET", "x");

        // The stored secret's token is cached as before.
        await kit.Client.SendAsync(source, get, ApiKit.Options(), Ct);
        Assert.Equal("Bearer access-1-stored", Sent(kit.Handler));
        var reads = kit.Store.Reads;

        // The override gets its own token with the typed secret, without reading the store or using the cached token.
        var typed = await kit.Client.SendAsync(source, get, Override(), Ct);
        Assert.Equal("Bearer access-2-typed", Sent(kit.Handler));
        Assert.Equal([Stored, Typed], server.SecretsSeen);
        Assert.Equal(reads, kit.Store.Reads);
        Assert.Equal("[redacted]", (string?)typed.Json!["token"]);
        Assert.Equal("[redacted]", (string?)typed.Json!["for"]);

        // A call with the stored secret still uses the cached token: the override did not replace it.
        await kit.Client.SendAsync(source, get, ApiKit.Options(), Ct);
        Assert.Equal("Bearer access-1-stored", Sent(kit.Handler));
        Assert.Equal(2, server.SecretsSeen.Count);

        // The override's token is not cached either: the next override call asks again.
        await kit.Client.SendAsync(source, get, Override(), Ct);
        Assert.Equal("Bearer access-3-typed", Sent(kit.Handler));
        Assert.Equal([Stored, Typed, Typed], server.SecretsSeen);
    }

    [Fact]
    public async Task An_override_first_leaves_no_token_behind_for_the_stored_secret()
    {
        var server = new OAuthServer();
        using var kit = new Kit(server.Respond);
        var source = ClientCredentials();
        await kit.Store.SetAsync(source.Id, SecretKind.Password, Stored, Ct);

        await kit.Client.SendAsync(source, new ApiRequest("GET", "x"), Override(), Ct);
        await kit.Client.SendAsync(source, new ApiRequest("GET", "x"), ApiKit.Options(), Ct);

        Assert.Equal("Bearer access-2-stored", Sent(kit.Handler));
        Assert.Equal([Typed, Stored], server.SecretsSeen);
    }

    [Fact]
    public async Task A_wrong_typed_client_secret_fails_with_the_secret_redacted()
    {
        var server = new OAuthServer();
        using var kit = new Kit(server.Respond);
        var source = ClientCredentials();
        kit.Store.FailReads = true;

        var e = await Expect.FailsAsync(() => kit.Client.SendAsync(source, new ApiRequest("GET", "x"), Override("wrong-typed-secret"), Ct), ErrorCode.ConnectionFailed);

        Assert.Contains("unknown secret [redacted]", e.Message, StringComparison.Ordinal);
        Assert.Equal(["wrong-typed-secret", "wrong-typed-secret"], server.SecretsSeen);
        Assert.DoesNotContain("wrong-typed-secret", e.Message, StringComparison.Ordinal);
    }

    private const string OpenApi = """{ "openapi": "3.0.0", "info": { "title": "T", "description": "key here" }, "paths": { "/a": { "get": { "summary": "A" } } } }""";

    [Fact]
    public async Task Describe_with_an_override_always_asks_the_api_and_keeps_nothing()
    {
        using var kit = new Kit(r => r.Uri.AbsolutePath == "/v1/openapi.json"
            ? Http.Json(OpenApi.Replace("here", r.Headers["Authorization"], StringComparison.Ordinal))
            : Http.Status(HttpStatusCode.NotFound));
        var source = With(ApiAuthKind.Bearer) with { OpenApiUrl = "/openapi.json" };
        await kit.Store.SetAsync(source.Id, SecretKind.Password, Stored, Ct);

        var stored = await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);
        Assert.Single(kit.Handler.Seen);
        Assert.Equal("key Bearer [redacted]", (string?)stored["description"]);

        kit.Store.FailReads = true;
        var typed = await kit.Client.DescribeAsync(source, null, Override(), Ct);
        Assert.Equal(2, kit.Handler.Seen.Count);
        Assert.Equal("Bearer " + Typed, kit.Handler.Seen[^1].Headers["Authorization"]);
        Assert.Equal("key Bearer [redacted]", (string?)typed["description"]);

        // The cache still holds the stored secret's document: no new request.
        kit.Store.FailReads = false;
        await kit.Client.DescribeAsync(source, null, ApiKit.Options(), Ct);
        Assert.Equal(2, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task Introspection_with_an_override_uses_it()
    {
        using var kit = new Kit(r => Http.Json("""{ "data": { "__schema": { "queryType": { "name": "Query" }, "types": [] } } }"""));
        var source = ApiKit.GraphQl(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" } });
        kit.Store.FailReads = true;

        await kit.Client.DescribeAsync(source, null, Override(), Ct);

        Assert.Equal(Typed, kit.Handler.Seen.Single().Headers["X-Api-Key"]);
    }
}
