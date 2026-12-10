using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;
using LocalMcp.Scripting.Tests.Worker;
using LocalMcp.Testing;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>
/// An <see cref="IScriptHost"/> whose API calls answer from handlers and are recorded; the database
/// members are the <see cref="FakeScriptHost"/>'s. For the <c>api</c> host object (PLAN 7g).
/// </summary>
internal sealed class ApiScriptHost : IScriptHost
{
    private readonly FakeScriptHost _db = new();
    private readonly ConcurrentQueue<(string Method, string Api, object Request)> _calls = new();

    public IReadOnlyList<(string Method, string Api, object Request)> Calls => _calls.ToArray();

    public Func<ApiRequest, ApiResponse> OnSend { get; set; } = _ => Response(200, new JsonObject { ["ok"] = true });

    public Func<GraphQlRequest, ApiResponse> OnGraphQl { get; set; } = _ => Response(200, new JsonObject { ["data"] = new JsonObject() });

    public static ApiResponse Response(int status, JsonNode? json, string? text = null, bool truncated = false) =>
        new(status, [new("Content-Type", "application/json"), new("Link", "<a>; rel=\"next\""), new("Link", "<b>; rel=\"last\"")], "application/json", json, text, truncated, 10, 2);

    public Task<string> OpenAsync(string profile, CancellationToken cancellationToken) => _db.OpenAsync(profile, cancellationToken);

    public Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) => _db.QueryAsync(profile, sql, parameters, cancellationToken);

    public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) => _db.ExecAsync(profile, sql, parameters, cancellationToken);

    public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken) => _db.TablesAsync(profile, schema, cancellationToken);

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) => _db.DescribeAsync(profile, table, cancellationToken);

    public Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) => _db.WorkspaceQueryAsync(sql, parameters, cancellationToken);

    public Task<ApiResponse> ApiGetAsync(string api, ApiRequest request, CancellationToken cancellationToken)
    {
        _calls.Enqueue(("get", api, request));
        return Task.FromResult(OnSend(request));
    }

    public Task<ApiResponse> ApiRequestAsync(string api, ApiRequest request, CancellationToken cancellationToken)
    {
        _calls.Enqueue(("request", api, request));
        return Task.FromResult(OnSend(request));
    }

    public Task<ApiResponse> ApiGraphQlAsync(string api, GraphQlRequest request, CancellationToken cancellationToken)
    {
        _calls.Enqueue(("graphql", api, request));
        return Task.FromResult(OnGraphQl(request));
    }
}

/// <summary>The script's <c>api</c> object (PLAN 7g) in the engine, and through the real worker process.</summary>
public sealed class ApiHostApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string?> OutputAsync(string source, IScriptHost host)
    {
        var result = await new InProcessScriptRunner().RunAsync(new ScriptRequest(source, [], EngineTestKit.FastLimits), host, Ct);
        return EngineTestKit.Json(result.Output);
    }

    [Fact]
    public async Task Api_get_sends_the_options_and_returns_a_plain_response_object()
    {
        var host = new ApiScriptHost();

        var output = await OutputAsync(
            """
            const r = api.get("shop", "v1/orders", { query: { status: "open", limit: 50, tag: ["a", "b"], skip: null }, headers: { Accept: "application/json" } });
            output({ status: r.status, ok: r.json.ok, link: r.headers.Link, type: r.content_type, text: r.text, truncated: r.truncated, proto: Object.getPrototypeOf(r) === Object.prototype });
            """,
            host);

        Assert.Equal("""{"status":200,"ok":true,"link":"<a>; rel=\"next\", <b>; rel=\"last\"","type":"application/json","text":null,"truncated":false,"proto":true}""", output);
        var (method, api, raw) = Assert.Single(host.Calls);
        var request = Assert.IsType<ApiRequest>(raw);
        Assert.Equal(("get", "shop"), (method, api));
        Assert.Equal("GET", request.Method);
        Assert.Equal("v1/orders", request.Path);
        Assert.Equal(["status=open", "limit=50", "tag=a", "tag=b"], request.Query.Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal("application/json", request.Headers["accept"]);
        Assert.Null(request.Body);
    }

    [Fact]
    public async Task Api_get_can_send_a_read_post_and_api_request_a_body_or_form()
    {
        var host = new ApiScriptHost();

        await OutputAsync(
            """
            api.get("shop", "v1/search", { method: "POST", body: { q: "pen" } });
            api.request("shop", "PUT", "v1/orders/1", { body: [1, { a: true }] });
            api.request("shop", "POST", "v1/orders", { form: { item: "pen", n: 2 } });
            output(null);
            """,
            host);

        var calls = host.Calls.Select(c => (c.Method, (ApiRequest)c.Request)).ToList();
        Assert.Equal(("get", "POST"), (calls[0].Method, calls[0].Item2.Method));
        Assert.Equal("""{"q":"pen"}""", calls[0].Item2.Body!.Json!.ToJsonString());
        Assert.Equal(("request", "PUT"), (calls[1].Method, calls[1].Item2.Method));
        Assert.Equal("""[1,{"a":true}]""", calls[1].Item2.Body!.Json!.ToJsonString());
        Assert.Equal(["item=pen", "n=2"], calls[2].Item2.Body!.Form!.Select(p => $"{p.Key}={p.Value}"));
    }

    [Fact]
    public async Task Api_graphql_sends_variables_and_operation_name()
    {
        var host = new ApiScriptHost { OnGraphQl = _ => ApiScriptHost.Response(200, new JsonObject { ["data"] = new JsonObject { ["n"] = 3 }, ["errors"] = new JsonArray() }) };

        var output = await OutputAsync(
            """output(api.graphql("graph", "query A($x: Int) { n(x: $x) }", { x: 1 }, "A").json.data.n);""",
            host);

        Assert.Equal("3", output);
        var request = Assert.IsType<GraphQlRequest>(Assert.Single(host.Calls).Request);
        Assert.Equal("""{"x":1}""", request.Variables!.ToJsonString());
        Assert.Equal("A", request.OperationName);
    }

    [Theory]
    [InlineData("""api.get("shop", "v1", { nope: 1 })""", "unknown property 'nope'")]
    [InlineData("""api.get("shop", "v1", { form: {} })""", "unknown property 'form'")]
    [InlineData("""api.request("shop", "POST", "v1", { body: {}, form: {} })""", "not both")]
    [InlineData("""api.get("shop", "v1", { query: { a: { b: 1 } } })""", "strings, numbers or booleans")]
    [InlineData("""api.get("shop", "v1", { headers: { A: ["x"] } })""", "one string value")]
    [InlineData("""api.get("shop", "v1", "x")""", "must be an object")]
    [InlineData("""api.graphql("graph", "{ a }", [1])""", "must be an object")]
    [InlineData("""api.get("", "v1")""", "must not be empty")]
    public async Task Bad_arguments_throw_usage_errors_the_script_can_catch(string call, string expected)
    {
        var host = new ApiScriptHost();

        var output = await OutputAsync($"try {{ {call}; output('no error'); }} catch (e) {{ output(e.code + ': ' + e.message); }}", host);

        Assert.StartsWith("\"USAGE: ", output, StringComparison.Ordinal);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task A_host_error_reaches_the_script_with_its_code_and_the_api_object_is_frozen()
    {
        var host = new ApiScriptHost { OnSend = _ => throw new LocalMcpException(ErrorCode.ApprovalDenied, "The user denied this request; it was not sent.") };

        var output = await OutputAsync(
            """
            let code;
            try { api.request("shop", "DELETE", "v1/orders/1"); } catch (e) { code = e.code; }
            let replaced = true;
            try { api.get = () => "hijacked"; } catch { replaced = false; }
            output({ code, frozen: Object.isExtensible(api) === false, still: typeof api.get, replaced: replaced && api.get() === "hijacked" });
            """,
            host);

        Assert.Equal("""{"code":"APPROVAL_DENIED","frozen":true,"still":"function","replaced":false}""", output);
    }

    [Fact]
    public async Task A_host_without_api_sources_refuses_api_calls()
    {
        var output = await EngineTestKit.OutputAsync("""try { api.get("shop", "v1"); } catch (e) { output(e.code + ': ' + e.message); }""");

        Assert.Equal($"\"USAGE: {IScriptHost.ApiCallsNotAvailable}\"", output);
    }

    [Fact]
    public async Task Api_calls_cross_the_worker_pipe_in_both_directions()
    {
        var probe = new ProbeRunner(o => o with { Engine = Scripting.Worker.WorkerEngines.JavaScript });
        var host = new ApiScriptHost
        {
            OnSend = r => ApiScriptHost.Response(r.Method == "GET" ? 200 : 201, new JsonObject { ["echo"] = r.Body?.Json?.DeepClone(), ["n"] = r.Query.Count }),
            OnGraphQl = g => ApiScriptHost.Response(200, new JsonObject { ["data"] = g.Variables?.DeepClone() }),
        };

        var result = await probe.RunAsync(
            """
            const a = api.get("shop", "v1/orders", { query: { s: "ä€", n: [1, 2] }, headers: { "X-Trace": "t" } });
            const b = api.request("shop", "POST", "v1/orders", { body: { item: "pen" } });
            const c = api.request("shop", "POST", "v1/orders", { form: { item: "ink" } });
            const d = api.graphql("graph", "query { x }", { v: [1, null] }, null);
            output([a.status, a.json.n, b.status, b.json.echo.item, c.status, d.json.data.v, a.headers["Content-Type"]]);
            """,
            host,
            cancellationToken: Ct);

        Assert.Equal("""[200,3,201,"pen",201,[1,null],"application/json"]""", result.Output!.ToJsonString());
        var sent = host.Calls.Select(c => c.Request).ToList();
        var get = Assert.IsType<ApiRequest>(sent[0]);
        Assert.Equal(["s=ä€", "n=1", "n=2"], get.Query.Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal("t", get.Headers["X-Trace"]);
        Assert.Equal(["item=ink"], Assert.IsType<ApiRequest>(sent[2]).Body!.Form!.Select(p => $"{p.Key}={p.Value}"));
        Assert.Null(Assert.IsType<GraphQlRequest>(sent[3]).OperationName);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task The_probe_engine_reaches_the_api_host_calls()
    {
        var probe = new ProbeRunner();
        var host = new ApiScriptHost { OnSend = r => throw new LocalMcpException(ErrorCode.UnknownApi, "There is no API named 'x'.") };

        var result = await probe.RunAsync(
            ProbeRunner.Steps(
                ProbeRunner.Op("api_graphql", ("api", "graph"), ("query", "{ a }")),
                ProbeRunner.Op("api_get", ("api", "x"), ("path", "v1"), ("catch", true))),
            host,
            cancellationToken: Ct);

        var results = Assert.IsType<JsonArray>(result.Output);
        Assert.Equal(200, (int)results[0]!["status"]!);
        Assert.Equal("UNKNOWN_API", (string?)results[1]!["error"]!["code"]);
    }
}
