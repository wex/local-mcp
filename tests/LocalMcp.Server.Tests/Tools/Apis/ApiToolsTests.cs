using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Apis;

/// <summary>The API tools (PLAN 7g) through the real server and the real Core API client, against a local test API.</summary>
public sealed class ApiToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public async Task List_apis_shows_what_an_agent_may_know_and_never_the_authentication()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Ask);
        await harness.Apis.SaveAsync(new ApiSource { Name = "off", Kind = ApiKind.Rest, BaseUrl = "https://off.example.com", EnabledForAgents = false }, Ct);
        var client = await harness.LocalAsync(Ct);

        var result = await client.CallToolAsync("list_apis", Args(), cancellationToken: Ct);
        var apis = Success(result).GetProperty("apis").EnumerateArray().ToList();

        Assert.Equal(["graph", "shop"], apis.Select(a => a.GetProperty("name").GetString()));
        var shop = apis[1];
        Assert.Equal("rest", shop.GetProperty("kind").GetString());
        Assert.Equal("The web shop's orders API.", shop.GetProperty("description").GetString());
        Assert.Equal(harness.Http.Base + "/api", shop.GetProperty("base_url").GetString());
        Assert.Equal("/v1", shop.GetProperty("allowed_paths")[0].GetString());
        Assert.Equal("/v1/search", shop.GetProperty("read_post_paths")[0].GetString());
        Assert.Equal(["Accept", "Accept-Language", "If-None-Match", "X-Trace"], shop.GetProperty("request_headers").EnumerateArray().Select(h => h.GetString()));
        Assert.Equal("ask", shop.GetProperty("write_mode").GetString());
        Assert.Equal(64 * 1024, shop.GetProperty("limits").GetProperty("max_bytes").GetInt64());
        Assert.Equal(20, shop.GetProperty("limits").GetProperty("timeout_seconds").GetInt64());
        Assert.False(shop.GetProperty("description_available").GetBoolean());
        Assert.Equal("graphql", apis[0].GetProperty("kind").GetString());
        Assert.True(apis[0].GetProperty("description_available").GetBoolean());

        var text = Structured(result).GetRawText();
        Assert.DoesNotContain("api_key", text, StringComparison.Ordinal);
        Assert.DoesNotContain(TestApiServer.ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("auth", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Api_get_reads_through_the_real_client_and_logs_the_redacted_url_and_status_without_the_body()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync(
            "api_get",
            Args(("api", "SHOP"), ("path", "v1/orders"), ("query", Json("""{"status": "open", "tag": ["a", "b"]}""")), ("headers", Json("""{"X-Trace": "t-1"}"""))),
            cancellationToken: Ct));

        Assert.Equal(200, result.GetProperty("status").GetInt32());
        Assert.Equal("application/json", result.GetProperty("content_type").GetString());
        Assert.Equal(2, result.GetProperty("json").GetArrayLength());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.StartsWith("application/json", result.GetProperty("headers").GetProperty("Content-Type").GetString(), StringComparison.Ordinal);

        var seen = Assert.Single(harness.Http.Requests);
        Assert.Equal("GET", seen.Method);
        Assert.Equal($"/api/v1/orders?status=open&tag=a&tag=b&api_key={TestApiServer.ApiKey}", seen.PathAndQuery);
        Assert.Equal("t-1", seen.Headers["X-Trace"]);

        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal("api_get", entry.Tool);
        Assert.Equal("shop", entry.Profile);
        Assert.Equal($"GET {harness.Http.Base}/api/v1/orders?status=open&tag=a&tag=b&api_key=[redacted]", entry.Statement);
        Assert.Equal(200, entry.HttpStatus);
        Assert.Null(entry.Error);
        Assert.Null(entry.ParametersJson);
        Assert.Contains("\"X-Trace\":\"t-1\"", entry.ArgumentsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("paid", JsonSerializer.Serialize(entry), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_api_that_repeats_its_key_has_it_redacted()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "/v1/echo")), cancellationToken: Ct));

        Assert.Equal("[redacted]", result.GetProperty("json").GetProperty("key").GetString());
        Assert.DoesNotContain(TestApiServer.ApiKey, result.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_non_2xx_answer_is_a_result_and_its_status_is_logged()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/nothing")), cancellationToken: Ct));

        Assert.Equal(404, result.GetProperty("status").GetInt32());
        Assert.Contains("no route", result.GetProperty("json").GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(404, Assert.Single(harness.Server.Activity.Entries).HttpStatus);
    }

    [Fact]
    public async Task A_read_post_is_allowed_only_on_the_read_post_paths()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var search = Success(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/search"), ("method", "POST"), ("body", Json("""{"q": "open"}"""))), cancellationToken: Ct));
        Assert.Equal(1, search.GetProperty("json").GetProperty("hits").GetArrayLength());
        Assert.Equal("""{"q":"open"}""", harness.Server.Activity.Entries.Single().ParametersJson);

        var message = Error(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders"), ("method", "POST"), ("body", Json("{}"))), cancellationToken: Ct), "USAGE");
        Assert.Contains("api_request", message, StringComparison.Ordinal);
        Assert.Single(harness.Http.Requests);
    }

    [Theory]
    [InlineData("../admin")]
    [InlineData("v1/%2e%2e/%2e%2e/admin")]
    [InlineData("http://evil.example.com/v1/orders")]
    [InlineData("v2/orders")]
    public async Task A_path_outside_the_api_is_refused_before_anything_is_sent(string path)
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        Error(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", path)), cancellationToken: Ct), "USAGE");
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task Headers_outside_the_allowed_set_are_refused()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        Error(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders"), ("headers", Json("""{"Authorization": "Bearer stolen"}"""))), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders"), ("headers", Json("""{"X-Other": "1"}"""))), cancellationToken: Ct), "USAGE");
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task Unknown_disabled_and_profile_names_fail_without_revealing_anything()
    {
        await using var harness = await ApiHarness.StartAsync();
        await harness.Apis.SaveAsync(harness.Shop with { EnabledForAgents = false }, Ct);
        var client = await harness.LocalAsync(Ct);

        var missing = Error(await client.CallToolAsync("api_get", Args(("api", "nope"), ("path", "v1/orders")), cancellationToken: Ct), "UNKNOWN_API");
        var disabled = Error(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/orders")), cancellationToken: Ct), "UNKNOWN_API");
        Assert.Equal(missing.Replace("'nope'", "'shop'", StringComparison.Ordinal), disabled);
        Assert.Contains("list_apis", missing, StringComparison.Ordinal);

        var profile = Error(await client.CallToolAsync("api_get", Args(("api", "sales"), ("path", "v1/orders")), cancellationToken: Ct), "USAGE");
        Assert.Contains("is a database profile", profile, StringComparison.Ordinal);

        // The loader fails as for any unknown profile; the message adds that the name is an API (PLAN 7i).
        harness.Server.Loader.OnLoad = (_, request, _) => throw new LocalMcpException(ErrorCode.UnknownProfile, $"Unknown profile '{request.Profile}'.");
        var api = Error(await client.CallToolAsync("workspace_load", Args(("profile", "graph"), ("sql", "select 1"), ("table", "t")), cancellationToken: Ct), "UNKNOWN_PROFILE");
        Assert.StartsWith("Unknown profile 'graph'.", api, StringComparison.Ordinal);
        Assert.Contains("'graph' is an API", api, StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task Max_bytes_lowers_the_cap_and_a_larger_body_comes_back_cut_as_text()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("api_get", Args(("api", "shop"), ("path", "v1/big"), ("max_bytes", 100)), cancellationToken: Ct));

        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.False(result.TryGetProperty("json", out _));
        Assert.Equal(100, result.GetProperty("text").GetString()!.Length);
        Assert.Contains("byte limit", result.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Contains("\"max_bytes\":100", harness.Server.Activity.Entries.Single().ArgumentsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_request_with_write_mode_never_is_refused_and_nothing_is_sent()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var message = Error(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "POST"), ("path", "v1/orders"), ("body", Json("""{"item": "pen"}"""))), cancellationToken: Ct), "WRITE_NOT_ALLOWED");

        Assert.Contains("'shop'", message, StringComparison.Ordinal);
        Assert.Empty(harness.Http.Requests);
        Assert.Empty(harness.Server.Approvals.Requests);
        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal((ErrorCode?)ErrorCode.WriteNotAllowed, entry.Error);
        Assert.Equal($"POST {harness.Http.Base}/api/v1/orders?api_key=[redacted]", entry.Statement);
        Assert.Equal("""{"item":"pen"}""", entry.ParametersJson);
    }

    [Fact]
    public async Task Api_request_with_write_mode_ask_shows_the_request_and_sends_it_once_allowed()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Ask);
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync(
            "api_request",
            Args(("api", "shop"), ("method", "post"), ("path", "/v1/orders"), ("query", Json("""{"notify": true}""")), ("body", Json("""{"item": "pen", "qty": 2}"""))),
            cancellationToken: Ct));

        var prompt = Assert.Single(harness.Server.Approvals.Requests);
        Assert.Equal(ApprovalKind.Http, prompt.Kind);
        Assert.Equal("api_request", prompt.Tool);
        Assert.Equal("shop", prompt.Profile);
        Assert.Equal($"POST {harness.Http.Base}/api/v1/orders?notify=true&api_key=[redacted]", prompt.Statement);
        Assert.Equal("""{"item":"pen","qty":2}""", prompt.ParametersJson);
        Assert.Null(prompt.Deadline);
        Assert.DoesNotContain(TestApiServer.ApiKey, JsonSerializer.Serialize(prompt), StringComparison.Ordinal);

        Assert.Equal(201, result.GetProperty("status").GetInt32());
        Assert.Equal("pen", result.GetProperty("json").GetProperty("received").GetProperty("item").GetString());
        var seen = Assert.Single(harness.Http.Requests);
        Assert.Equal("POST", seen.Method);
        Assert.Equal("""{"item":"pen","qty":2}""", seen.Body);

        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal(201, entry.HttpStatus);
        Assert.Equal(prompt.Statement, entry.Statement);
        Assert.Null(entry.Error);
    }

    [Fact]
    public async Task A_denied_request_is_not_sent()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Ask);
        harness.Server.Approvals.Decision = ApprovalDecision.Deny;
        var client = await harness.LocalAsync(Ct);

        var message = Error(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "DELETE"), ("path", "v1/orders/1")), cancellationToken: Ct), "APPROVAL_DENIED");

        Assert.Equal("The user denied this request; it was not sent.", message);
        Assert.Equal("null", Assert.Single(harness.Server.Approvals.Requests).ParametersJson);
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task Write_mode_allow_sends_without_asking_and_a_form_is_shown_as_an_object()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Allow);
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "POST"), ("path", "v1/orders"), ("form", Json("""{"item": "pen", "tag": ["a", "b"]}"""))), cancellationToken: Ct));

        Assert.Equal(201, result.GetProperty("status").GetInt32());
        Assert.Empty(harness.Server.Approvals.Requests);
        Assert.Equal("item=pen&tag=a&tag=b", Assert.Single(harness.Http.Requests).Body);
        Assert.Equal("""{"item":"pen","tag":["a","b"]}""", harness.Server.Activity.Entries.Single().ParametersJson);
    }

    [Fact]
    public async Task Api_request_refuses_reads_and_bad_requests_before_asking()
    {
        await using var harness = await ApiHarness.StartAsync(shopWrites: WriteMode.Ask);
        var client = await harness.LocalAsync(Ct);

        Error(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "GET"), ("path", "v1/orders")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "POST"), ("path", "../admin")), cancellationToken: Ct), "USAGE");

        // A header the client refuses is refused before the prompt by IApiClient.Check (PLAN 7i).
        Error(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "POST"), ("path", "v1/orders"), ("headers", Json("""{"Cookie": "a=b"}"""))), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("api_request", Args(("api", "shop"), ("method", "POST"), ("path", "v1/orders"), ("body", Json("{}")), ("form", Json("""{"a": 1}"""))), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("api_request", Args(("api", "graph"), ("method", "POST"), ("path", "v1")), cancellationToken: Ct), "USAGE");

        Assert.Empty(harness.Server.Approvals.Requests);
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task A_graphql_query_reads_and_its_errors_come_back_as_data()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "query Orders($s: String) { orders(status: $s) { id secret } }"), ("variables", Json("""{"s": "open"}"""))), cancellationToken: Ct));

        Assert.Equal(200, result.GetProperty("status").GetInt32());
        Assert.Equal(1, result.GetProperty("json").GetProperty("data").GetProperty("orders").GetArrayLength());
        Assert.Equal(1, result.GetProperty("json").GetProperty("errors").GetArrayLength());
        Assert.Empty(harness.Server.Approvals.Requests);
        var sent = JsonNode.Parse(Assert.Single(harness.Http.Requests).Body)!;
        Assert.Equal("open", sent["variables"]!["s"]!.GetValue<string>());

        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal("graphql", entry.Tool);
        Assert.Equal("graph", entry.Profile);
        Assert.StartsWith("query Orders", entry.Statement, StringComparison.Ordinal);
        Assert.Equal("""{"s":"open"}""", entry.ParametersJson);
        Assert.Equal(200, entry.HttpStatus);
    }

    [Fact]
    public async Task A_graphql_mutation_is_a_write_gated_by_the_write_mode()
    {
        await using var harness = await ApiHarness.StartAsync(graphWrites: WriteMode.Never);
        var client = await harness.LocalAsync(Ct);
        const string Mutation = "mutation Add($item: String!) { addOrder(item: $item) { id } }";

        Error(await client.CallToolAsync("graphql", Args(("api", "graph"), ("query", Mutation), ("variables", Json("""{"item": "pen"}"""))), cancellationToken: Ct), "WRITE_NOT_ALLOWED");
        Assert.Empty(harness.Http.Requests);

        await harness.Apis.SaveAsync(harness.Graph with { WriteMode = WriteMode.Ask }, Ct);
        var result = Success(await client.CallToolAsync("graphql", Args(("api", "graph"), ("query", Mutation), ("variables", Json("""{"item": "pen"}"""))), cancellationToken: Ct));

        var prompt = Assert.Single(harness.Server.Approvals.Requests);
        Assert.Equal(ApprovalKind.GraphQl, prompt.Kind);
        Assert.Equal("graph", prompt.Profile);
        Assert.Equal(Mutation, prompt.Statement);
        Assert.Equal("""{"item":"pen"}""", prompt.ParametersJson);
        Assert.Equal(7, result.GetProperty("json").GetProperty("data").GetProperty("addOrder").GetProperty("id").GetInt32());
        Assert.Single(harness.Http.Requests);
    }

    [Fact]
    public async Task A_graphql_subscription_or_a_rest_api_is_refused()
    {
        await using var harness = await ApiHarness.StartAsync(graphWrites: WriteMode.Allow);
        var client = await harness.LocalAsync(Ct);

        Error(await client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "subscription { orderAdded { id } }")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("graphql", Args(("api", "shop"), ("query", "{ orders { id } }")), cancellationToken: Ct), "USAGE");
        Error(await client.CallToolAsync("graphql", Args(("api", "graph"), ("query", "query A { a } query B { b }")), cancellationToken: Ct), "USAGE");
        Assert.Empty(harness.Http.Requests);
    }

    [Fact]
    public async Task Api_describe_summarises_the_openapi_document()
    {
        await using var harness = await ApiHarness.StartAsync();
        await harness.Apis.SaveAsync(harness.Shop with { OpenApiUrl = "openapi.json" }, Ct);
        harness.Http.Override = async (context, _) =>
        {
            if (context.Request.Path != "/api/openapi.json")
            {
                return false;
            }

            await TestApiServer.JsonAsync(context, 200, JsonNode.Parse("""
                {"openapi": "3.0.0", "info": {"title": "Shop", "version": "1"},
                 "paths": {"/v1/orders": {"get": {"summary": "List orders", "parameters": [{"name": "status", "in": "query", "schema": {"type": "string"}}]}}}}
                """)!);
            return true;
        };
        var client = await harness.LocalAsync(Ct);

        var result = Success(await client.CallToolAsync("api_describe", Args(("api", "shop")), cancellationToken: Ct));

        Assert.Equal("shop", result.GetProperty("api").GetString());
        Assert.Equal("rest", result.GetProperty("kind").GetString());
        Assert.Contains("/v1/orders", result.GetProperty("summary").GetRawText(), StringComparison.Ordinal);
        Assert.Contains("List orders", result.GetProperty("summary").GetRawText(), StringComparison.Ordinal);
        Assert.Equal("api_describe", harness.Server.Activity.Entries.Single().Tool);
    }

    [Fact]
    public async Task Api_describe_without_a_description_fails_with_api_error()
    {
        await using var harness = await ApiHarness.StartAsync();
        var client = await harness.LocalAsync(Ct);

        var message = Error(await client.CallToolAsync("api_describe", Args(("api", "shop")), cancellationToken: Ct), "API_ERROR");
        Assert.Contains("no OpenAPI document", message, StringComparison.Ordinal);
    }
}
