using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Ipc;
using LocalMcp.Testing;

namespace LocalMcp.Scripting.Tests.Ipc;

public sealed class IpcMessageTests
{
    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Parameters_keep_their_type_across_the_wire()
    {
        object?[] values = [null, true, false, "s", 42L, 7, (short)-3, (byte)200, ulong.MaxValue, 1.5, double.NaN, double.PositiveInfinity, 0.1f, 12.30m, -0.000001m];

        var wire = IpcValues.EncodeParameters(values);
        var back = IpcValues.DecodeParameters(JsonNode.Parse(wire.ToJsonString())!.AsArray());

        Assert.Equal<object?>(
            [null, true, false, "s", 42L, 7L, -3L, 200L, 18446744073709551615m, 1.5, double.NaN, double.PositiveInfinity, (double)0.1f, 12.30m, -0.000001m],
            back);
        Assert.Equal("12.30", ((decimal)back[13]!).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("""[null,true,false,"s",{"long":"42"}""", wire.ToJsonString()[..34]);
    }

    [Fact]
    public void An_unsupported_parameter_type_is_USAGE()
    {
        var ex = Assert.Throws<LocalMcpException>(() => IpcValues.EncodeParameters(["ok", new DateTime(2026, 1, 1)]));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("Parameter 2", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("[1.5]")]
    [InlineData("[[1]]")]
    [InlineData("""[{"long":1}]""")]
    [InlineData("""[{"long":"1.5"}]""")]
    [InlineData("""[{"long":"99999999999999999999"}]""")]
    [InlineData("""[{"decimal":"1e5"}]""")]
    [InlineData("""[{"decimal":"1,000"}]""")]
    [InlineData("""[{"double":"x"}]""")]
    [InlineData("""[{"int":"1"}]""")]
    [InlineData("""[{"long":"1","double":"1"}]""")]
    [InlineData("""[{}]""")]
    public void Untagged_or_malformed_parameters_are_violations(string json)
    {
        Assert.Throws<IpcProtocolException>(() => IpcValues.DecodeParameters(JsonNode.Parse(json)!.AsArray()));
    }

    [Fact]
    public void Limits_round_trip_and_reject_bad_values()
    {
        var limits = new ScriptLimits
        {
            Timeout = TimeSpan.FromMilliseconds(1500),
            MaxMemoryBytes = 1 << 20,
            MaxRecursionDepth = 10,
            MaxStatements = 100,
            MaxConsoleBytes = 5,
            MaxOutputBytes = 6,
        };

        Assert.Equal(limits, IpcValues.DecodeLimits(Parse(IpcValues.EncodeLimits(limits).ToJsonString())));

        var zero = IpcValues.EncodeLimits(limits);
        zero["max_statements"] = 0;
        Assert.Throws<IpcProtocolException>(() => IpcValues.DecodeLimits(zero));

        var extra = IpcValues.EncodeLimits(limits);
        extra["max_cpu"] = 1;
        Assert.Throws<IpcProtocolException>(() => IpcValues.DecodeLimits(extra));

        var missing = IpcValues.EncodeLimits(limits);
        missing.Remove("timeout_ms");
        Assert.Throws<IpcProtocolException>(() => IpcValues.DecodeLimits(missing));
    }

    [Theory]
    [InlineData("""{"type":"hello"}""")]
    [InlineData("""{"v":1,"type":"hello"}""")]
    [InlineData("""{"v":"1","type":"hello"}""")]
    [InlineData("""{"v":2.5,"type":"hello"}""")]
    [InlineData("""{"v":2}""")]
    [InlineData("""{"v":2,"type":7}""")]
    public void A_message_without_the_current_version_and_a_type_is_a_violation(string json)
    {
        Assert.Throws<IpcProtocolException>(() => IpcMessage.TypeOf(Parse(json)));
    }

    [Fact]
    public void Error_objects_round_trip_every_code_and_reject_unknown_ones()
    {
        foreach (var code in Enum.GetValues<ErrorCode>())
        {
            Assert.Equal((code, "m"), IpcMessage.ReadError(IpcMessage.Error(code, "m")));
        }

        Assert.Throws<IpcProtocolException>(() => IpcMessage.ReadError(Parse("""{"code":"DROP_TABLE","message":"m"}""")));
        Assert.Throws<IpcProtocolException>(() => IpcMessage.ReadError(Parse("""{"code":"USAGE","message":"m","x":1}""")));
        Assert.Throws<IpcProtocolException>(() => IpcMessage.ReadError(Parse("""{"code":"USAGE"}""")));
    }

    [Fact]
    public async Task A_valid_call_is_run_through_the_host_with_decoded_values()
    {
        var ct = TestContext.Current.CancellationToken;
        IReadOnlyList<object?>? seen = null;
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, p, _) =>
            {
                seen = p;
                return Task.FromResult(new QueryResult([new ColumnInfo("a", "INT")], [new JsonObject { ["a"] = 1 }], 1, false, 2));
            },
        };

        var call = HostCallDispatcher.Parse(
            Parse("""{"v":2,"type":"call","id":3,"method":"query","profile":"p","sql":"select ?","params":[{"long":"5"},"x",null]}"""),
            previousId: 2);
        var result = await call.Invoke(host, ct);

        Assert.Equal(3, call.Id);
        Assert.Equal(["query:p:select ?"], host.Calls);
        Assert.Equal<object?>([5L, "x", null], seen);
        Assert.Equal("""{"columns":[{"name":"a","type":"INT"}],"rows":[{"a":1}],"row_count":1,"truncated":false,"elapsed_ms":2}""", result!.ToJsonString());
    }

    [Theory]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"drop","profile":"p"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"query","profile":"p","sql":"s","password":"x"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"query","sql":"s"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"query","profile":1,"sql":"s"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"query","profile":"p","sql":"s","params":{}}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"describe","profile":"p"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"tables","profile":"p","schema":5}""")]
    [InlineData("""{"v":2,"type":"call","id":"1","method":"tables","profile":"p"}""")]
    [InlineData("""{"v":2,"type":"call","method":"tables","profile":"p"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"workspace.query","profile":"p","sql":"s"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.get","api":"a","path":"p"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.get","api":"a","http_method":"GET","path":"p","url":"http://x"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.get","api":"a","http_method":"GET","path":"p","query":[["a"]]}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.get","api":"a","http_method":"GET","path":"p","query":[["a",1]]}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.get","api":"a","http_method":"GET","path":"p","headers":{"a":1}}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.request","api":"a","http_method":"POST","path":"p","body":{},"form":[]}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.request","api":"a","http_method":"POST","path":"p","body":null}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.graphql","api":"a"}""")]
    [InlineData("""{"v":2,"type":"call","id":1,"method":"api.graphql","api":"a","query":"q","variables":[1]}""")]
    public void A_malformed_call_is_a_violation(string json)
    {
        Assert.Throws<IpcProtocolException>(() => HostCallDispatcher.Parse(Parse(json), previousId: 0));
    }

    [Fact]
    public async Task Api_calls_are_decoded_for_the_host_and_their_response_encoded()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new LocalMcp.Scripting.Tests.Engine.ApiScriptHost();

        var get = HostCallDispatcher.Parse(
            Parse("""{"v":2,"type":"call","id":1,"method":"api.get","api":"shop","http_method":"GET","path":"v1","query":[["a","1"],["a","2"]],"headers":{"Accept":"text/csv"}}"""),
            previousId: 0);
        var result = await get.Invoke(host, ct);
        var request = Assert.IsType<ApiRequest>(host.Calls.Single().Request);
        Assert.Equal(["a=1", "a=2"], request.Query.Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal("text/csv", request.Headers["accept"]);
        Assert.Equal(200, (int)result!["status"]!);
        Assert.Equal("Content-Type", (string?)result["headers"]![0]!["key"]);

        var post = HostCallDispatcher.Parse(Parse("""{"v":2,"type":"call","id":2,"method":"api.request","api":"shop","http_method":"POST","path":"v1","form":[["x","y"]]}"""), previousId: 1);
        await post.Invoke(host, ct);
        Assert.Equal("y", Assert.IsType<ApiRequest>(host.Calls[1].Request).Body!.Form![0].Value);

        var graph = HostCallDispatcher.Parse(Parse("""{"v":2,"type":"call","id":3,"method":"api.graphql","api":"g","query":"{ a }","variables":{"v":1},"operation_name":"A"}"""), previousId: 2);
        await graph.Invoke(host, ct);
        var gql = Assert.IsType<GraphQlRequest>(host.Calls[2].Request);
        Assert.Equal(("{ a }", """{"v":1}""", "A"), (gql.Query, gql.Variables!.ToJsonString(), gql.OperationName));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(5)]
    public void Call_ids_must_increase(long id)
    {
        Assert.Throws<IpcProtocolException>(() =>
            HostCallDispatcher.Parse(Parse($$"""{"v":2,"type":"call","id":{{id}},"method":"tables","profile":"p"}"""), previousId: 5));
    }
}
