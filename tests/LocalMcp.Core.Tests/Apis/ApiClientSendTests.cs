using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Apis;

/// <summary>Classification, headers, bodies, redirects and redaction of <see cref="ApiClient"/>.</summary>
public sealed class ApiClientSendTests
{
    private static CancellationToken Ct => ApiKit.Ct;

    [Theory]
    [InlineData("GET", "items", ApiOperation.Read)]
    [InlineData("get", "items", ApiOperation.Read)]
    [InlineData("HEAD", "items", ApiOperation.Read)]
    [InlineData("POST", "items", ApiOperation.Write)]
    [InlineData("POST", "search", ApiOperation.Read)]
    [InlineData("POST", "search/advanced", ApiOperation.Read)]
    [InlineData("POST", "searches", ApiOperation.Write)]
    [InlineData("PUT", "search", ApiOperation.Write)]
    [InlineData("PATCH", "items/1", ApiOperation.Write)]
    [InlineData("DELETE", "items/1", ApiOperation.Write)]
    public void Methods_are_classified(string method, string path, ApiOperation expected)
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { ReadPostPaths = ["/search"] });
        Assert.Equal(expected, kit.Client.Classify(source, new ApiRequest(method, path)));
    }

    [Theory]
    [InlineData("OPTIONS")]
    [InlineData("TRACE")]
    [InlineData("CONNECT")]
    [InlineData("")]
    [InlineData("GET ")]
    public void Other_methods_are_refused(string method)
    {
        using var kit = new ApiKit();
        if (method == "GET ")
        {
            // Surrounding space is trimmed.
            Assert.Equal(ApiOperation.Read, kit.Client.Classify(ApiKit.Rest(), new ApiRequest(method, "x")));
            return;
        }

        Expect.Fails(() => kit.Client.Classify(ApiKit.Rest(), new ApiRequest(method, "x")), ErrorCode.Usage);
    }

    [Fact]
    public void A_read_post_path_with_dot_segments_is_refused_not_classified()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { ReadPostPaths = ["/search"] });
        Expect.Fails(() => kit.Client.Classify(source, new ApiRequest("POST", "search/../items")), ErrorCode.Usage);
    }

    [Fact]
    public async Task The_app_sets_user_agent_accept_and_default_headers_and_sends_no_cookies()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { DefaultHeaders = new Dictionary<string, string> { ["Accept-Version"] = "2", ["Accept"] = "application/vnd.x+json" } });
        await kit.GetAsync(source, "items", headers: new Dictionary<string, string> { ["Accept-Language"] = "fi", ["If-None-Match"] = "\"abc\"" });

        var seen = kit.Handler.Seen.Single();
        Assert.StartsWith("local-mcp/", seen.Headers["User-Agent"], StringComparison.Ordinal);
        Assert.Equal("2", seen.Headers["Accept-Version"]);
        Assert.Equal("application/vnd.x+json", seen.Headers["Accept"]);
        Assert.Equal("fi", seen.Headers["Accept-Language"]);
        Assert.Equal("\"abc\"", seen.Headers["If-None-Match"]);
        Assert.False(seen.Headers.ContainsKey("Cookie"));
        Assert.False(seen.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task An_agent_header_replaces_a_default_one()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { DefaultHeaders = new Dictionary<string, string> { ["Accept"] = "application/json" } });
        await kit.GetAsync(source, "items", headers: new Dictionary<string, string> { ["accept"] = "text/csv" });
        Assert.Equal("text/csv", kit.Handler.Seen.Single().Headers["Accept"]);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    [InlineData("Host")]
    [InlineData("User-Agent")]
    [InlineData("Content-Length")]
    [InlineData("Transfer-Encoding")]
    [InlineData("Connection")]
    [InlineData("TE")]
    [InlineData("Upgrade")]
    [InlineData("Proxy-Anything")]
    [InlineData("X-Api-Key")]
    [InlineData("X-Custom")]
    [InlineData("Bad Header")]
    [InlineData("Bad:Header")]
    public async Task Agents_cannot_set_other_or_forbidden_headers(string name)
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" } });
        await kit.Secrets.SetAsync(source.Id, "key-123456", Ct);
        await Expect.FailsAsync(() => kit.GetAsync(source, "items", headers: new Dictionary<string, string> { [name] = "x" }), ErrorCode.Usage);
        Assert.Empty(kit.Handler.Seen);
    }

    [Fact]
    public async Task A_source_can_allow_more_headers_but_never_forbidden_ones()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest(configure: s => s with { AllowedRequestHeaders = ["X-Tenant", "Authorization"] });
        await kit.GetAsync(source, "items", headers: new Dictionary<string, string> { ["x-tenant"] = "42" });
        Assert.Equal("42", kit.Handler.Seen.Single().Headers["X-Tenant"]);

        await Expect.FailsAsync(() => kit.GetAsync(source, "items", headers: new Dictionary<string, string> { ["Authorization"] = "Bearer mine" }), ErrorCode.Usage);
    }

    [Fact]
    public async Task Header_values_with_line_breaks_are_refused()
    {
        using var kit = new ApiKit();
        await Expect.FailsAsync(() => kit.GetAsync(ApiKit.Rest(), "items", headers: new Dictionary<string, string> { ["Accept"] = "text/plain\r\nX-Evil: 1" }), ErrorCode.Usage);
    }

    [Fact]
    public async Task Json_and_form_bodies_are_sent()
    {
        using var kit = new ApiKit();
        var source = ApiKit.Rest();
        await kit.Client.SendAsync(source, new ApiRequest("POST", "items") { Body = new ApiBody { Json = new JsonObject { ["name"] = "a" } } }, ApiKit.Options(), Ct);
        await kit.Client.SendAsync(source, new ApiRequest("PUT", "items/1") { Body = new ApiBody { Form = [new("a", "1 2"), new("b", "&")] } }, ApiKit.Options(), Ct);

        var seen = kit.Handler.Seen;
        Assert.Equal("POST", seen[0].Method);
        Assert.Equal("application/json", seen[0].ContentType);
        Assert.Equal("{\"name\":\"a\"}", seen[0].Body);
        Assert.Equal("PUT", seen[1].Method);
        Assert.Equal("application/x-www-form-urlencoded", seen[1].ContentType);
        Assert.Equal("a=1+2&b=%26", seen[1].Body);
    }

    [Fact]
    public async Task A_get_with_a_body_is_refused()
    {
        using var kit = new ApiKit();
        await Expect.FailsAsync(
            () => kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("GET", "items") { Body = new ApiBody { Json = new JsonObject() } }, ApiKit.Options(), Ct),
            ErrorCode.Usage);
    }

    [Fact]
    public async Task Rest_calls_to_a_graphql_source_and_back_are_refused()
    {
        using var kit = new ApiKit();
        await Expect.FailsAsync(() => kit.GetAsync(ApiKit.GraphQl(), "x"), ErrorCode.Usage);
        await Expect.FailsAsync(() => kit.Client.GraphQlAsync(ApiKit.Rest(), new GraphQlRequest("{ a }"), ApiKit.Options(), Ct), ErrorCode.Usage);
    }

    [Fact]
    public async Task Json_is_parsed_and_only_selected_headers_are_kept()
    {
        using var kit = new ApiKit(_ =>
        {
            var response = Http.Json("{\"items\":[1,2]}");
            response.Headers.TryAddWithoutValidation("ETag", "\"v1\"");
            response.Headers.TryAddWithoutValidation("Link", "<https://api.example.com/v1/items?page=2>; rel=\"next\"");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "9");
            response.Headers.TryAddWithoutValidation("RateLimit-Reset", "30");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "session=abc");
            response.Headers.TryAddWithoutValidation("WWW-Authenticate", "Bearer realm=x");
            response.Headers.TryAddWithoutValidation("X-Internal", "secret-ish");
            return response;
        });

        var result = await kit.GetAsync(ApiKit.Rest(), "items");

        Assert.Equal(200, result.Status);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("[1,2]", result.Json!["items"]!.ToJsonString());
        Assert.Null(result.Text);
        Assert.False(result.Truncated);
        var names = result.Headers.Select(h => h.Key).ToList();
        Assert.Contains("ETag", names);
        Assert.Contains("Link", names);
        Assert.Contains("X-RateLimit-Remaining", names);
        Assert.Contains("RateLimit-Reset", names);
        Assert.Contains("Content-Type", names);
        Assert.DoesNotContain("Set-Cookie", names);
        Assert.DoesNotContain("WWW-Authenticate", names);
        Assert.DoesNotContain("X-Internal", names);
    }

    [Fact]
    public async Task Json_suffix_types_and_sniffed_json_are_parsed()
    {
        using var kit = new ApiKit(r => r.Uri.AbsolutePath.EndsWith("problem", StringComparison.Ordinal)
            ? Http.Json("{\"title\":\"Not found\"}", HttpStatusCode.NotFound, "application/problem+json")
            : Http.Bytes(Encoding.UTF8.GetBytes(" [ {\"a\":1} ]"), null));

        var problem = await kit.GetAsync(ApiKit.Rest(), "problem");
        Assert.Equal(404, problem.Status);
        Assert.Equal("Not found", (string?)problem.Json!["title"]);

        var sniffed = await kit.GetAsync(ApiKit.Rest(), "sniffed");
        Assert.Null(sniffed.ContentType);
        Assert.Equal(1, (int)sniffed.Json![0]!["a"]!);
    }

    [Fact]
    public async Task Invalid_json_comes_back_as_text()
    {
        using var kit = new ApiKit(_ => Http.Json("{not json"));
        var result = await kit.GetAsync(ApiKit.Rest(), "x");
        Assert.Null(result.Json);
        Assert.Equal("{not json", result.Text);
    }

    [Fact]
    public async Task Text_is_returned_and_cut_at_the_byte_cap()
    {
        var text = string.Concat(Enumerable.Repeat("äbc", 100));
        using var kit = new ApiKit(_ => Http.Text(text, "text/csv"));

        var whole = await kit.GetAsync(ApiKit.Rest(), "x");
        Assert.Equal(text, whole.Text);
        Assert.False(whole.Truncated);

        // 9 bytes end inside the third "ä" (2 bytes), which is left out.
        var cut = await kit.GetAsync(ApiKit.Rest(), "x", ApiKit.Options(maxBytes: 9));
        Assert.True(cut.Truncated);
        Assert.Equal(10, cut.Bytes);
        Assert.Equal("äbcäbc", cut.Text);
    }

    [Fact]
    public async Task Oversize_json_is_not_parsed_and_its_start_comes_back_as_text()
    {
        var json = new JsonArray([.. Enumerable.Range(0, 1000).Select(i => (JsonNode)i)]).ToJsonString();
        using var kit = new ApiKit(_ => Http.Json(json));
        var result = await kit.GetAsync(ApiKit.Rest(), "x", ApiKit.Options(maxBytes: 100));

        Assert.True(result.Truncated);
        Assert.Null(result.Json);
        Assert.Equal(json[..100], result.Text);
        Assert.Equal(101, result.Bytes);
    }

    [Fact]
    public async Task Binary_bodies_are_described_not_returned()
    {
        using var kit = new ApiKit(_ => Http.Bytes(new byte[5000], "image/png"));
        var result = await kit.GetAsync(ApiKit.Rest(), "logo");

        Assert.Null(result.Json);
        Assert.Equal("The response body (image/png, 5000 bytes) is not JSON or text, so it was not returned.", result.Text);
        Assert.Equal(5000, result.Bytes);
    }

    [Fact]
    public async Task Head_and_no_content_have_no_body()
    {
        using var kit = new ApiKit(r => r.Method == "HEAD" ? Http.Json("{}") : Http.Status(HttpStatusCode.NoContent));
        var head = await kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("HEAD", "x"), ApiKit.Options(), Ct);
        var none = await kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("DELETE", "x/1"), ApiKit.Options(), Ct);
        Assert.Null(head.Json);
        Assert.Equal(0, head.Bytes);
        Assert.Equal(204, none.Status);
        Assert.Null(none.Json);
        Assert.Null(none.Text);
    }

    [Fact]
    public async Task An_error_status_is_a_result()
    {
        using var kit = new ApiKit(_ => Http.Json("{\"error\":\"nope\"}", HttpStatusCode.UnprocessableEntity));
        var result = await kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("POST", "items") { Body = new ApiBody { Json = new JsonObject() } }, ApiKit.Options(), Ct);
        Assert.Equal(422, result.Status);
        Assert.Equal("nope", (string?)result.Json!["error"]);
    }

    [Fact]
    public async Task Same_origin_redirects_under_the_base_are_followed_for_reads()
    {
        using var kit = new ApiKit(r => r.Uri.AbsolutePath switch
        {
            "/v1/old" => Http.Redirect("/v1/new", HttpStatusCode.MovedPermanently),
            "/v1/new" => Http.Redirect("https://api.example.com/v1/newest?x=1", HttpStatusCode.TemporaryRedirect),
            _ => Http.Json("{\"ok\":true}"),
        });

        var result = await kit.GetAsync(ApiKit.Rest(), "old");

        Assert.Equal(200, result.Status);
        Assert.Equal(["https://api.example.com/v1/old", "https://api.example.com/v1/new", "https://api.example.com/v1/newest?x=1"], kit.Handler.Seen.Select(s => s.Uri.AbsoluteUri));
    }

    [Theory]
    [InlineData("https://evil.example/v1/items")]
    [InlineData("//evil.example/v1/items")]
    [InlineData("http://api.example.com/v1/items")]
    [InlineData("https://api.example.com:444/v1/items")]
    [InlineData("/v2/items")]
    [InlineData("/v1/admin")]
    [InlineData("/v1/items/%2e%2e/admin")]
    public async Task Foreign_redirects_are_returned_not_followed(string location)
    {
        using var kit = new ApiKit(_ => Http.Redirect(location));
        var source = ApiKit.Rest(configure: s => s with { AllowedPaths = ["/items"] });

        var result = await kit.GetAsync(source, "items");

        Assert.Equal(302, result.Status);
        Assert.Single(kit.Handler.Seen);
        Assert.Contains(result.Headers, h => h.Key == "Location");
    }

    [Fact]
    public async Task Redirects_are_followed_at_most_five_times()
    {
        var n = 0;
        using var kit = new ApiKit(_ => Http.Redirect($"/v1/hop{++n}"));
        var result = await kit.GetAsync(ApiKit.Rest(), "start");
        Assert.Equal(302, result.Status);
        Assert.Equal(6, kit.Handler.Seen.Count);
    }

    [Fact]
    public async Task Writes_never_follow_redirects()
    {
        using var kit = new ApiKit(_ => Http.Redirect("/v1/elsewhere", HttpStatusCode.TemporaryRedirect));
        var result = await kit.Client.SendAsync(ApiKit.Rest(), new ApiRequest("POST", "items") { Body = new ApiBody { Json = new JsonObject() } }, ApiKit.Options(), Ct);
        Assert.Equal(307, result.Status);
        Assert.Single(kit.Handler.Seen);
    }

    [Fact]
    public async Task Echoed_secrets_are_redacted_in_body_headers_and_text()
    {
        const string Key = "sk_live_0123456789abcdef";
        using var kit = new ApiKit(r =>
        {
            var echo = new JsonObject
            {
                ["headers"] = new JsonObject { ["x-api-key"] = r.Headers["X-Api-Key"] },
                ["url"] = r.Uri.AbsoluteUri + "?key=" + Uri.EscapeDataString(Key),
                ["nested"] = new JsonArray("prefix " + Key + " suffix"),
                [Key] = "as a name",
            };
            var response = Http.Json(echo);
            response.Headers.TryAddWithoutValidation("Location", "https://api.example.com/v1/x?key=" + Key);
            response.Headers.TryAddWithoutValidation("X-RateLimit-Policy", Key);
            return response;
        });
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" } });
        await kit.Secrets.SetAsync(source.Id, Key, Ct);

        var result = await kit.GetAsync(source, "echo");

        var all = result.Json!.ToJsonString() + string.Join("|", result.Headers.Select(h => h.Value));
        Assert.DoesNotContain(Key, all, StringComparison.Ordinal);
        Assert.DoesNotContain("0123456789abcdef", all, StringComparison.Ordinal);
        Assert.Equal("[redacted]", (string?)result.Json!["headers"]!["x-api-key"]);
        Assert.Equal("prefix [redacted] suffix", (string?)result.Json!["nested"]![0]);
        Assert.Equal("as a name", (string?)result.Json!["[redacted]"]);
        Assert.Contains(result.Headers, h => h.Key == "Location" && h.Value == "https://api.example.com/v1/x?key=[redacted]");
    }

    [Fact]
    public async Task A_secret_cut_off_at_the_end_of_truncated_text_is_redacted_too()
    {
        const string Key = "tok_ABCDEFGHIJKLMNOP";
        using var kit = new ApiKit(_ => Http.Text("hello " + Key + " world"));
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } });
        await kit.Secrets.SetAsync(source.Id, Key, Ct);

        var result = await kit.GetAsync(source, "x", ApiKit.Options(maxBytes: 16));

        Assert.True(result.Truncated);
        Assert.Equal("hello [redacted]", result.Text);
    }

    [Fact]
    public async Task Numbers_that_are_secrets_are_redacted()
    {
        using var kit = new ApiKit(_ => Http.Json("{\"pin\":98765432,\"other\":1}"));
        var source = ApiKit.Rest(configure: s => s with { Auth = new ApiAuth { Kind = ApiAuthKind.Bearer } });
        await kit.Secrets.SetAsync(source.Id, "98765432", Ct);
        var result = await kit.GetAsync(source, "x");
        Assert.Equal("[redacted]", (string?)result.Json!["pin"]);
        Assert.Equal(1, (int)result.Json!["other"]!);
    }
}
