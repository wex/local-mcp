using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>
/// <see cref="IApiClient.Check(ApiSource, ApiRequest)"/> and its GraphQL form (PLAN 7i): every
/// refusal the send paths make before sending is made by Check too, with the same message, and
/// Check never touches the network or the secret store.
/// </summary>
public sealed class ApiClientCheckTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    private static readonly ApiSource Rest = ApiKit.Rest(configure: s => s with
    {
        AllowedPaths = ["/customers", "/orders"],
        AllowedRequestHeaders = ["X-Trace"],
        Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" },
    });

    private static readonly ApiSource RestKeyInQuery = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyQuery, Name = "api_key" } });

    private static readonly ApiSource Graph = ApiKit.GraphQl();

    private static JsonNode Nested(int depth)
    {
        JsonNode node = new JsonObject();
        for (var i = 1; i < depth; i++)
        {
            node = new JsonObject { ["a"] = node };
        }

        return node;
    }

    private static ApiRequest Get(string path) => new("GET", path);

    /// <summary>Every REST refusal before sending: the source, the request, and a part of the message.</summary>
    private static readonly Dictionary<string, (ApiSource Source, ApiRequest Request, string Message)> RestRefusals = new()
    {
        ["graphql source"] = (Graph, Get("customers"), "is a GraphQL API"),
        ["unknown method"] = (Rest, new ApiRequest("TRACE", "customers"), "The method 'TRACE' is not allowed"),
        ["empty method"] = (Rest, new ApiRequest(string.Empty, "customers"), "is not allowed: use GET"),
        ["dot segment"] = (Rest, Get("customers/../orders"), "cannot be used"),
        ["empty segment"] = (Rest, Get("customers//1"), "cannot be used"),
        ["backslash"] = (Rest, Get("customers\\1"), "cannot be used"),
        ["question mark"] = (Rest, Get("customers?x=1"), "cannot be used"),
        ["fragment"] = (Rest, Get("customers#x"), "cannot be used"),
        ["encoded slash"] = (Rest, Get("customers%2F1"), "cannot be used"),
        ["invalid escape"] = (Rest, Get("customers/%C3"), "cannot be used"),
        ["absolute url"] = (Rest, Get("https://evil.example.com/customers"), "cannot be used"),
        ["outside allowed paths"] = (Rest, Get("invoices"), "is not under the paths"),
        ["prefix is not a segment"] = (Rest, Get("customersX"), "is not under the paths"),
        ["invalid base url"] = (Rest with { BaseUrl = "ftp://api.example.com/v1" }, Get("customers"), "The base URL of the API 'shop' is not valid"),
        ["too many query parameters"] = (Rest, Get("customers") with { Query = [.. Enumerable.Range(0, 201).Select(i => new KeyValuePair<string, string>("p" + i, "1"))] }, "query parameters can be sent"),
        ["empty query name"] = (Rest, Get("customers") with { Query = [new(string.Empty, "1")] }, "A query parameter has an empty name"),
        ["api key query parameter"] = (RestKeyInQuery, Get("customers") with { Query = [new("API_KEY", "x")] }, "carries the API key"),
        ["query too long"] = (Rest, Get("customers") with { Query = [new("q", new string('a', 20_000))] }, "The query is longer than"),
        ["invalid header name"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["Bad Header"] = "1" } }, "is not a valid header name"),
        ["authorization header"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer x" } }, "is set by local-mcp"),
        ["host header"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["host"] = "evil.example.com" } }, "is set by local-mcp"),
        ["cookie header"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["Cookie"] = "a=b" } }, "is set by local-mcp"),
        ["sec- header"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["Sec-Fetch-Site"] = "none" } }, "is set by local-mcp"),
        ["proxy- header"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["Proxy-Foo"] = "1" } }, "is set by local-mcp"),
        ["api key header"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["x-api-key"] = "mine" } }, "is set by local-mcp"),
        ["header not allowed"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["X-Other"] = "1" } }, "is not allowed for the API 'shop'"),
        ["header value line break"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["X-Trace"] = "a\r\nX-Evil: 1" } }, "has a line break or control character"),
        ["header value nul"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["Accept"] = "a\0b" } }, "has a line break or control character"),
        ["header value too long"] = (Rest, Get("customers") with { Headers = new Dictionary<string, string> { ["X-Trace"] = new string('a', ApiHeaderRules.MaxValueLength + 1) } }, "or is longer than"),
        ["get with a body"] = (Rest, Get("customers") with { Body = new ApiBody { Json = new JsonObject() } }, "A GET request has no body"),
        ["head with a form"] = (Rest, new ApiRequest("HEAD", "customers") { Body = new ApiBody { Form = [new("a", "b")] } }, "A HEAD request has no body"),
        ["json body too large"] = (Rest, new ApiRequest("POST", "customers") { Body = new ApiBody { Json = JsonValue.Create(new string('a', (int)ApiClient.MaxRequestBodyBytes)) } }, "The request body is larger than"),
        ["json body too deep"] = (Rest, new ApiRequest("POST", "customers") { Body = new ApiBody { Json = Nested(ApiClient.MaxRequestBodyDepth + 1) } }, "The request body is nested more than 64 levels deep"),
        ["form field without a name"] = (Rest, new ApiRequest("PUT", "customers/1") { Body = new ApiBody { Form = [new(string.Empty, "b")] } }, "A form field has an empty name"),
        ["form too large"] = (Rest, new ApiRequest("POST", "orders") { Body = new ApiBody { Form = [new("a", new string('b', (int)(ApiClient.MaxRequestBodyBytes / 3) + 1))] } }, "The form body is larger than"),
    };

    /// <summary>Every GraphQL refusal before sending.</summary>
    private static readonly Dictionary<string, (ApiSource Source, GraphQlRequest Request, string Message)> GraphQlRefusals = new()
    {
        ["rest source"] = (Rest, new GraphQlRequest("{ a }"), "is not a GraphQL API"),
        ["empty document"] = (Graph, new GraphQlRequest("  "), "The GraphQL document is empty"),
        ["syntax error"] = (Graph, new GraphQlRequest("query { a "), "The GraphQL document"),
        ["type definition"] = (Graph, new GraphQlRequest("type A { b: Int }"), "starts a type system definition"),
        ["only fragments"] = (Graph, new GraphQlRequest("fragment F on A { b }"), "has no operation"),
        ["subscription"] = (Graph, new GraphQlRequest("subscription { ticks }"), "GraphQL subscriptions are not supported"),
        ["two operations without a name"] = (Graph, new GraphQlRequest("query A { a } query B { b }"), "give operation_name"),
        ["unknown operation name"] = (Graph, new GraphQlRequest("query A { a }") { OperationName = "B" }, "has no operation named 'B'"),
        ["document too long"] = (Graph, new GraphQlRequest("{ a }" + new string(' ', GraphQlDocument.MaxLength)), "is longer than"),
        ["variables too large"] = (Graph, new GraphQlRequest("query($v: String) { a(v: $v) }") { Variables = new JsonObject { ["v"] = new string('a', (int)ApiClient.MaxRequestBodyBytes) } }, "The GraphQL request is larger than"),
        ["variables too deep"] = (Graph, new GraphQlRequest("query($v: In) { a(v: $v) }") { Variables = (JsonObject)Nested(ApiClient.MaxRequestBodyDepth + 1) }, "The GraphQL variables are nested more than 64 levels deep"),
        ["invalid endpoint"] = (Graph with { BaseUrl = "http://api.example.com/graphql" }, new GraphQlRequest("{ a }"), "The base URL of the API 'graph' is not valid"),
    };

    public static TheoryData<string> RestCases => [.. RestRefusals.Keys];

    public static TheoryData<string> GraphQlCases => [.. GraphQlRefusals.Keys];

    /// <summary>A client whose network and secret store fail the test when they are touched.</summary>
    private static ApiClient Untouchable(out FailingHandler handler)
    {
        handler = new FailingHandler();
        return new ApiClient(new FailingSecretStore(), new FakeTimeProvider(), handler);
    }

    [Theory]
    [MemberData(nameof(RestCases))]
    public async Task Check_refuses_every_rest_request_SendAsync_refuses_before_sending(string name)
    {
        var (source, request, message) = RestRefusals[name];
        using var kit = new ApiKit();
        await kit.Secrets.SetAsync(source.Id, "key-0001", Ct);

        var sent = await Expect.FailsAsync(() => kit.Client.SendAsync(source, request, ApiKit.Options(), Ct), ErrorCode.Usage);
        Assert.Empty(kit.Handler.Seen);

        using var client = Untouchable(out var handler);
        var checkedOnly = Expect.Fails(() => client.Check(source, request), ErrorCode.Usage);

        Assert.Contains(message, sent.Message, StringComparison.Ordinal);
        Assert.Equal(sent.Message, checkedOnly.Message);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [MemberData(nameof(GraphQlCases))]
    public async Task Check_refuses_every_graphql_request_GraphQlAsync_refuses_before_sending(string name)
    {
        var (source, request, message) = GraphQlRefusals[name];
        using var kit = new ApiKit();

        var sent = await Expect.FailsAsync(() => kit.Client.GraphQlAsync(source, request, ApiKit.Options(), Ct), ErrorCode.Usage);
        Assert.Empty(kit.Handler.Seen);

        using var client = Untouchable(out var handler);
        var checkedOnly = Expect.Fails(() => client.Check(source, request), ErrorCode.Usage);

        Assert.Contains(message, sent.Message, StringComparison.Ordinal);
        Assert.Equal(sent.Message, checkedOnly.Message);
        Assert.Equal(0, handler.Calls);
    }

    public static TheoryData<string> AcceptedRest => ["get", "get with query and headers", "read post", "post json", "put form", "patch at the limit of nesting", "delete", "head"];

    private static ApiRequest Accepted(string name) => name switch
    {
        "get" => Get("customers"),
        "get with query and headers" => Get("/customers/42") with
        {
            Query = [new("page", "2")],
            Headers = new Dictionary<string, string> { ["Accept"] = "application/json", ["x-trace"] = "abc\tdef", ["If-None-Match"] = "\"e1\"" },
        },
        "read post" => new ApiRequest("post", "orders/search") { Body = new ApiBody { Json = new JsonObject { ["q"] = "x" } } },
        "post json" => new ApiRequest("POST", "customers") { Body = new ApiBody { Json = new JsonObject { ["name"] = "Änne" } } },
        "put form" => new ApiRequest("PUT", "customers/1") { Body = new ApiBody { Form = [new("a", "b")] } },
        "patch at the limit of nesting" => new ApiRequest("PATCH", "customers/1") { Body = new ApiBody { Json = Nested(ApiClient.MaxRequestBodyDepth) } },
        "delete" => new ApiRequest("DELETE", "customers/1"),
        "head" => new ApiRequest("HEAD", "customers"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(AcceptedRest))]
    public async Task Check_accepts_what_SendAsync_sends_without_any_network_or_secret(string name)
    {
        var request = Accepted(name);
        using var client = Untouchable(out var handler);
        client.Check(Rest, request);
        Assert.Equal(0, handler.Calls);

        using var kit = new ApiKit();
        await kit.Secrets.SetAsync(Rest.Id, "key-0001", Ct);
        await kit.Client.SendAsync(Rest, request, ApiKit.Options(), Ct);
        Assert.Single(kit.Handler.Seen);
    }

    [Fact]
    public async Task Check_accepts_graphql_queries_and_mutations_without_any_network_or_secret()
    {
        var source = Graph with { Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } };
        GraphQlRequest[] requests =
        [
            new("{ customers { id } }"),
            new("query A { a } mutation B { b }") { OperationName = "B" },
            new("mutation($v: In) { add(v: $v) { id } }") { Variables = new JsonObject { ["v"] = Nested(ApiClient.MaxRequestBodyDepth - 1) } },
        ];

        using var client = Untouchable(out var handler);
        foreach (var request in requests)
        {
            client.Check(source, request);
        }

        Assert.Equal(0, handler.Calls);

        using var kit = new ApiKit();
        await kit.Secrets.SetAsync(source.Id, "token-0001", Ct);
        foreach (var request in requests)
        {
            await kit.Client.GraphQlAsync(source, request, ApiKit.Options(), Ct);
        }

        Assert.Equal(requests.Length, kit.Handler.Seen.Count);
    }

    [Fact]
    public void Check_through_the_interface_is_the_client_s_own()
    {
        using var client = Untouchable(out _);
        IApiClient api = client;
        Expect.Fails(() => api.Check(Rest, Get("invoices")), ErrorCode.Usage);
        Expect.Fails(() => api.Check(Graph, new GraphQlRequest("subscription { a }")), ErrorCode.Usage);
    }

    /// <summary>Fails the test on any request.</summary>
    private sealed class FailingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Fail($"Check sent a request to {request.RequestUri}.");
            throw new InvalidOperationException();
        }
    }
}
