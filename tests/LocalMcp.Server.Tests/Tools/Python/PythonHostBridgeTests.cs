using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools.Python.Bridge;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>
/// The per-run bridge (WP 10B) through a C# pipe client: who may connect, the token, frame
/// limits, and each request reaching <see cref="IScriptHost"/> with errors mapped to wire codes.
/// </summary>
public sealed class PythonHostBridgeTests : IAsyncLifetime
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(500);

    private readonly string _runFolder = BridgeFixture.NewRunFolder();
    private readonly BridgeTestHost _host = new();
    private IPythonHostBridge _bridge = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The bridge's pipe is Windows only.");
        _bridge = await BridgeFixture.Factory().StartAsync(_host, _runFolder, [JsonValue.Create("a"), JsonValue.Create(2), null], Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_bridge is not null)
        {
            await _bridge.DisposeAsync();
        }

        BridgeFixture.DeleteRunFolder(_runFolder);
    }

    [Fact]
    public void Start_writes_the_package_and_makes_a_random_name_and_token()
    {
        Assert.Equal(Path.Combine(_runFolder, ".localmcp"), _bridge.ModuleDirectory);
        Assert.True(File.Exists(Path.Combine(_bridge.ModuleDirectory, "localmcp", "__init__.py")));
        var source = File.ReadAllBytes(Path.Combine(_bridge.ModuleDirectory, "localmcp", "__init__.py"));
        Assert.False(source.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }), "no BOM");
        Assert.Contains("class HostError(Exception)", Encoding.UTF8.GetString(source), StringComparison.Ordinal);

        Assert.Matches("^local-mcp-py-[0-9a-f]{32}$", _bridge.PipeName);
        Assert.Matches("^[0-9a-f]{64}$", _bridge.Token);
        Assert.Null(_bridge.Output);
    }

    [Fact]
    public async Task Two_bridges_have_different_names_and_tokens()
    {
        var other = await BridgeFixture.Factory().StartAsync(_host, _runFolder, [], Ct);
        await using (other)
        {
            Assert.NotEqual(_bridge.PipeName, other.PipeName);
            Assert.NotEqual(_bridge.Token, other.Token);
        }
    }

    [Fact]
    public async Task The_right_token_gets_the_args()
    {
        var (client, welcome) = await BridgeTestClient.HelloAsync(_bridge.PipeName, _bridge.Token, Ct);
        await using (client)
        {
            Assert.NotNull(welcome);
            Assert.True((bool)welcome["ok"]!);
            Assert.Equal(1, (int)welcome["protocol"]!);
            Assert.Equal("""["a",2,null]""", welcome["args"]!.ToJsonString());
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task The_pipe_is_owned_by_and_open_only_to_the_current_user_and_denied_to_the_network()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        await using var client = await BridgeTestClient.ConnectAsync(_bridge.PipeName, TimeSpan.FromSeconds(5), Ct);
        var security = client.Pipe.GetAccessControl();
        var user = WindowsIdentity.GetCurrent().User!;
        Assert.Equal(user, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.All(rules.Where(r => r.AccessControlType == AccessControlType.Allow), r => Assert.Equal(user, r.IdentityReference));
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)));
    }

    [Fact]
    public async Task A_wrong_token_is_dropped_and_the_bridge_accepts_no_one_after_it()
    {
        var (client, welcome) = await BridgeTestClient.HelloAsync(_bridge.PipeName, new string('0', 64), Ct);
        await using (client)
        {
            Assert.Null(welcome);
        }

        await AssertCannotConnectAsync();
    }

    [Fact]
    public async Task A_first_frame_without_a_token_is_dropped()
    {
        await using var client = await BridgeTestClient.ConnectAsync(_bridge.PipeName, TimeSpan.FromSeconds(5), Ct);
        await client.SendAsync(new JsonObject { ["id"] = 1, ["method"] = "open", ["profile"] = "sales" }, Ct);
        Assert.Null(await client.ReadAsync(Ct));
        Assert.Empty(_host.Calls);
        await AssertCannotConnectAsync();
    }

    [Fact]
    public async Task A_first_frame_that_is_not_json_is_dropped()
    {
        await using var client = await BridgeTestClient.ConnectAsync(_bridge.PipeName, TimeSpan.FromSeconds(5), Ct);
        await client.SendRawAsync(Encoding.UTF8.GetBytes(_bridge.Token), Ct);
        Assert.Null(await client.ReadAsync(Ct));
    }

    [Fact]
    public async Task A_client_that_sends_nothing_is_dropped_after_the_handshake_timeout()
    {
        var bridge = await BridgeFixture.Factory(handshakeTimeout: TimeSpan.FromMilliseconds(200)).StartAsync(_host, _runFolder, [], Ct);
        await using (bridge)
        {
            await using var client = await BridgeTestClient.ConnectAsync(bridge.PipeName, TimeSpan.FromSeconds(5), Ct);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            Assert.Null(await client.ReadAsync(wait.Token));
        }
    }

    [Fact]
    public async Task A_second_connection_is_refused_while_the_first_is_connected_and_after_it_left()
    {
        var (client, welcome) = await BridgeTestClient.HelloAsync(_bridge.PipeName, _bridge.Token, Ct);
        Assert.NotNull(welcome);
        await AssertCannotConnectAsync();

        await client.DisposeAsync();
        await AssertCannotConnectAsync();
    }

    [Fact]
    public async Task An_oversize_frame_closes_the_connection_for_good()
    {
        var (client, _) = await BridgeTestClient.HelloAsync(_bridge.PipeName, _bridge.Token, Ct);
        await using (client)
        {
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, BridgeFrames.MaxFrameBytes + 1);
            await client.SendHeaderAsync(header, Ct);
            Assert.Null(await client.ReadAsync(Ct));
        }

        await AssertCannotConnectAsync();
    }

    [Fact]
    public async Task An_oversize_handshake_is_dropped()
    {
        await using var client = await BridgeTestClient.ConnectAsync(_bridge.PipeName, TimeSpan.FromSeconds(5), Ct);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 1024 * 1024);
        await client.SendHeaderAsync(header, Ct);
        Assert.Null(await client.ReadAsync(Ct));
    }

    [Fact]
    public async Task A_request_that_is_not_json_gets_USAGE_and_the_connection_stays()
    {
        await using var client = await ConnectAsync();
        await client.SendRawAsync("{not json"u8.ToArray(), Ct);
        var response = await client.ReadAsync(Ct);
        Assert.Equal("USAGE", (string)response!["error"]!["code"]!);

        Assert.Equal("sales", (string)(await client.ResultAsync("open", new() { ["profile"] = "Sales" }, Ct))!);
    }

    [Fact]
    public async Task Open_returns_the_canonical_name_and_maps_host_errors()
    {
        await using var client = await ConnectAsync();
        Assert.Equal("sales", (string)(await client.ResultAsync("open", new() { ["profile"] = "Sales" }, Ct))!);
        Assert.Equal("UNKNOWN_PROFILE: No profile named 'missing'.", await client.ErrorAsync("open", new() { ["profile"] = "missing" }, Ct));
        Assert.Equal("USAGE: localmcp.open(profile): profile must be a str.", await client.ErrorAsync("open", new() { ["profile"] = 5 }, Ct));
        Assert.Equal("USAGE: localmcp.open(profile): profile must not be empty.", await client.ErrorAsync("open", new() { ["profile"] = " " }, Ct));
    }

    [Fact]
    public async Task An_unexpected_host_exception_is_INTERNAL_without_its_details()
    {
        await using var client = await ConnectAsync();
        Assert.Equal("INTERNAL: A host call failed unexpectedly.", await client.ErrorAsync("open", new() { ["profile"] = "boom" }, Ct));
    }

    [Fact]
    public async Task Unknown_methods_and_fields_are_USAGE()
    {
        await using var client = await ConnectAsync();
        Assert.StartsWith("USAGE: Unknown request 'shell'", await client.ErrorAsync("shell", [], Ct), StringComparison.Ordinal);
        Assert.Equal(
            "USAGE: localmcp.open(profile): unexpected field 'extra' in the request.",
            await client.ErrorAsync("open", new() { ["profile"] = "x", ["extra"] = 1 }, Ct));
    }

    [Fact]
    public async Task Query_decodes_parameters_and_returns_run_js_shaped_results()
    {
        await using var client = await ConnectAsync();
        var result = (await client.ResultAsync("query", new()
        {
            ["profile"] = "sales",
            ["sql"] = "SELECT ? truncate",
            ["params"] = new JsonArray(null, true, "ä", 42, -9223372036854775808, 1.5, 1e300, new JsonObject { ["decimal"] = "12.30" }),
        }, Ct))!.AsObject();

        var call = _host.Last("query");
        Assert.Equal("sales", call.Values[0]);
        Assert.Equal("SELECT ? truncate", call.Values[1]);
        Assert.Equal(new object?[] { null, true, "ä", 42L, long.MinValue, 1.5, 1e300, 12.30m }, (IReadOnlyList<object?>)call.Values[2]!);
        Assert.Equal("12.30", ((decimal)((IReadOnlyList<object?>)call.Values[2]!)[7]!).ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal("""[{"name":"index","type":"INT8"},{"name":"type","type":"TEXT"},{"name":"value","type":"TEXT"}]""", result["columns"]!.ToJsonString());
        Assert.Equal(8, result["rows"]!.AsArray().Count);
        Assert.Equal(8, (int)result["row_count"]!);
        Assert.True((bool)result["truncated"]!);
        Assert.Equal("Int64", (string)result["rows"]![3]!["type"]!);
    }

    [Theory]
    [InlineData("[9223372036854775808]", "USAGE: params[0] is an integer outside the 64-bit range; pass it as a str or a Decimal.")]
    [InlineData("[1e400]", "USAGE: params[0] is outside the range of a float; pass it as a str or a Decimal.")]
    [InlineData("""[{"decimal":"1e40"}]""", "USAGE: params[0] is a Decimal outside the range the app can bind (28 significant digits); pass it as a str.")]
    [InlineData("""[[1]]""", "USAGE: params[0] is a list; each parameter must be None, bool, int, float, str, Decimal, datetime, date, time, bytes or UUID.")]
    [InlineData("""[{"a":1}]""", "USAGE: params[0] is a dict; each parameter must be None, bool, int, float, str, Decimal, datetime, date, time, bytes or UUID.")]
    [InlineData("""{"a":1}""", "USAGE: params must be a list or tuple of values, e.g. [1, 'a'].")]
    public async Task Bad_parameters_are_USAGE(string parameters, string expected)
    {
        await using var client = await ConnectAsync();
        Assert.Equal(expected, await client.ErrorAsync("query", new() { ["profile"] = "p", ["sql"] = "SELECT ?", ["params"] = JsonNode.Parse(parameters) }, Ct));
        Assert.DoesNotContain(_host.Calls, c => c.Method == "query");
    }

    [Fact]
    public async Task Exec_tables_describe_and_workspace_query_reach_the_host()
    {
        await using var client = await ConnectAsync();
        Assert.Equal("""{"rows_affected":2,"elapsed_ms":3}""", (await client.ResultAsync("exec", new() { ["profile"] = "sales", ["sql"] = "UPDATE t SET a = ?", ["params"] = new JsonArray(1, 2) }, Ct))!.ToJsonString());
        Assert.Equal("APPROVAL_DENIED: The user denied the statement.", await client.ErrorAsync("exec", new() { ["profile"] = "sales", ["sql"] = "deny", ["params"] = null }, Ct));

        var tables = (await client.ResultAsync("tables", new() { ["profile"] = "sales", ["schema"] = null }, Ct))!.ToJsonString();
        Assert.Equal("""[{"schema":"public","name":"orders","kind":"table"},{"schema":"public","name":"recent","kind":"view"}]""", tables);
        _ = await client.ResultAsync("tables", new() { ["profile"] = "sales", ["schema"] = "audit" }, Ct);
        Assert.Equal("audit", _host.Last("tables").Values[1]);

        var description = (await client.ResultAsync("describe", new() { ["profile"] = "sales", ["table"] = "orders" }, Ct))!.AsObject();
        Assert.Equal("orders", (string)description["name"]!);
        Assert.Equal("""["id"]""", description["primary_key"]!.ToJsonString());
        Assert.Equal("'x'", (string)description["columns"]![1]!["default"]!);
        Assert.True((bool)description["columns"]![1]!["nullable"]!);

        var rows = (await client.ResultAsync("workspace_query", new() { ["sql"] = "SELECT ?", ["params"] = new JsonArray("x") }, Ct))!.AsObject();
        Assert.Equal("String", (string)rows["rows"]![0]!["type"]!);
        Assert.Equal("QUERY_ERROR: syntax error at or near \"fail\"", await client.ErrorAsync("workspace_query", new() { ["sql"] = "fail" }, Ct));
    }

    [Fact]
    public async Task Api_get_builds_the_request_like_run_js_and_returns_the_response_shape()
    {
        await using var client = await ConnectAsync();
        var response = (await client.ResultAsync("api_get", new()
        {
            ["api"] = "crm",
            ["path"] = "v1/customers",
            ["http_method"] = "POST",
            ["query"] = new JsonObject { ["page"] = 2, ["tag"] = new JsonArray("a", "b"), ["skip"] = null, ["flag"] = true },
            ["headers"] = new JsonObject { ["Accept"] = "application/json" },
            ["body"] = new JsonObject { ["filter"] = "x" },
        }, Ct))!.AsObject();

        Assert.Equal(201, (int)response["status"]!);
        Assert.Equal("""{"Content-Type":"application/json","X-Rate":"1, 2"}""", response["headers"]!.ToJsonString());
        Assert.Equal("application/json", (string)response["content_type"]!);
        Assert.False((bool)response["truncated"]!);
        Assert.Null(response["text"]);
        var echo = response["json"]!;
        Assert.Equal("POST", (string)echo["method"]!);
        Assert.Equal("v1/customers", (string)echo["path"]!);
        Assert.Equal("""[["page","2"],["tag","a"],["tag","b"],["flag","true"]]""", echo["query"]!.ToJsonString());
        Assert.Equal("""{"Accept":"application/json"}""", echo["headers"]!.ToJsonString());
        Assert.Equal("""{"filter":"x"}""", echo["body"]!.ToJsonString());

        _ = await client.ResultAsync("api_get", new() { ["api"] = "crm", ["path"] = "v1", ["http_method"] = null, ["query"] = null, ["headers"] = null }, Ct);
        Assert.Equal("GET", ((ApiRequest)_host.Last("api_get").Values[1]!).Method);

        Assert.Equal("UNKNOWN_API: No API named 'missing'.", await client.ErrorAsync("api_get", new() { ["api"] = "missing", ["path"] = "x" }, Ct));
        Assert.Equal(
            "USAGE: localmcp.api.get(api, path, query, headers, method, body): headers: the header 'A' needs one str value.",
            await client.ErrorAsync("api_get", new() { ["api"] = "crm", ["path"] = "x", ["headers"] = new JsonObject { ["A"] = new JsonArray("1") } }, Ct));
        Assert.Equal(
            "USAGE: localmcp.api.get(api, path, query, headers, method, body): query must be a dict of names and values.",
            await client.ErrorAsync("api_get", new() { ["api"] = "crm", ["path"] = "x", ["query"] = "a=1" }, Ct));
        Assert.StartsWith(
            "USAGE: localmcp.api.get(api, path, query, headers, method, body): unexpected field 'form'",
            await client.ErrorAsync("api_get", new() { ["api"] = "crm", ["path"] = "x", ["form"] = new JsonObject() }, Ct),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_request_sends_a_body_or_a_form_but_not_both()
    {
        await using var client = await ConnectAsync();
        var echo = (await client.ResultAsync("api_request", new()
        {
            ["api"] = "crm",
            ["http_method"] = "PATCH",
            ["path"] = "v1/customers/7",
            ["form"] = new JsonObject { ["name"] = "Ä", ["n"] = 1.5 },
        }, Ct))!["json"]!;
        Assert.Equal("PATCH", (string)echo["method"]!);
        Assert.Equal("""[["name","Ä"],["n","1.5"]]""", echo["form"]!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Null(echo["body"]);

        Assert.Equal(
            "USAGE: localmcp.api.request(api, method, path, query, headers, body, form): pass either body (sent as JSON) or form (sent as form fields), not both.",
            await client.ErrorAsync("api_request", new() { ["api"] = "crm", ["http_method"] = "POST", ["path"] = "x", ["body"] = 1, ["form"] = new JsonObject() }, Ct));
        Assert.Equal(
            "USAGE: localmcp.api.request(api, method, path, query, headers, body, form): method must be a str.",
            await client.ErrorAsync("api_request", new() { ["api"] = "crm", ["path"] = "x" }, Ct));
    }

    [Fact]
    public async Task Graphql_passes_variables_and_the_operation_name()
    {
        await using var client = await ConnectAsync();
        var echo = (await client.ResultAsync("graphql", new()
        {
            ["api"] = "gh",
            ["query"] = "query Q($n: Int) { a }",
            ["variables"] = new JsonObject { ["n"] = 3 },
            ["operation_name"] = "Q",
        }, Ct))!["json"]!;
        Assert.Equal("""{"query":"query Q($n: Int) { a }","variables":{"n":3},"operation_name":"Q"}""", echo.ToJsonString());
        Assert.Equal(
            "USAGE: localmcp.api.graphql(api, query, variables, operation_name): variables must be a dict.",
            await client.ErrorAsync("graphql", new() { ["api"] = "gh", ["query"] = "{ a }", ["variables"] = new JsonArray() }, Ct));
    }

    [Fact]
    public async Task Output_keeps_the_last_value_and_survives_the_end_of_the_run()
    {
        await using (var client = await ConnectAsync())
        {
            Assert.Null(await client.ResultAsync("output", new() { ["value"] = 1 }, Ct));
            Assert.Null(await client.ResultAsync("output", new() { ["value"] = new JsonObject { ["text"] = "ä€", ["n"] = new JsonArray(1, 2) } }, Ct));
        }

        await _bridge.DisposeAsync();
        Assert.Equal("""{"text":"ä€","n":[1,2]}""", _bridge.Output!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public async Task Output_over_the_limit_is_LIMIT_EXCEEDED_and_the_earlier_output_stays()
    {
        var bridge = await BridgeFixture.Factory(ScriptLimits.Default with { MaxOutputBytes = 20 }).StartAsync(_host, _runFolder, [], Ct);
        await using (bridge)
        {
            var (client, _) = await BridgeTestClient.HelloAsync(bridge.PipeName, bridge.Token, Ct);
            await using (client)
            {
                Assert.Null(await client.ResultAsync("output", new() { ["value"] = "small" }, Ct));
                Assert.StartsWith(
                    "LIMIT_EXCEEDED: The script output is 32 bytes of JSON; the limit is 20 bytes.",
                    await client.ErrorAsync("output", new() { ["value"] = new string('x', 30) }, Ct),
                    StringComparison.Ordinal);

                // Non-ASCII counts as UTF-8, as JSON.stringify's text does in run_js: 9 characters, 20 bytes with the quotes.
                Assert.Null(await client.ResultAsync("output", new() { ["value"] = "ääääääääà" }, Ct));
            }

            Assert.Equal("ääääääääà", (string)bridge.Output!);
        }
    }

    [Fact]
    public async Task Output_nested_too_deep_is_USAGE()
    {
        await using var client = await ConnectAsync();
        JsonNode value = new JsonArray();
        for (var i = 0; i < 70; i++)
        {
            value = new JsonArray(value);
        }

        Assert.Equal(
            "USAGE: localmcp.output(value): the value is nested more than 64 levels deep; flatten it.",
            await client.ErrorAsync("output", new() { ["value"] = value }, Ct));
    }

    [Fact]
    public async Task Import_file_resolves_the_name_in_the_run_folder_and_takes_the_format_from_the_extension()
    {
        Directory.CreateDirectory(Path.Combine(_runFolder, "out"));
        await File.WriteAllTextAsync(Path.Combine(_runFolder, "out", "readings.csv"), "a\n1\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(_runFolder, "book.xlsx"), "x", Ct);
        await using var client = await ConnectAsync();

        var info = (await client.ResultAsync("import_file", new() { ["table"] = "readings", ["name"] = "out/readings.csv", ["replace"] = true, ["sheet"] = null }, Ct))!.AsObject();
        Assert.Equal("""{"name":"readings","columns":[{"name":"CSV","type":"VARCHAR"}],"row_count":4}""", info.ToJsonString());
        var call = _host.Last("import_file");
        Assert.Equal(new object?[] { "readings", Path.Combine(_runFolder, "out", "readings.csv"), FileFormat.Csv, true, null }, call.Values);

        _ = await client.ResultAsync("import_file", new() { ["table"] = "book", ["name"] = Path.Combine(_runFolder, "book.xlsx"), ["sheet"] = "Data" }, Ct);
        Assert.Equal(new object?[] { "book", Path.Combine(_runFolder, "book.xlsx"), FileFormat.Xlsx, false, "Data" }, _host.Last("import_file").Values);

        Assert.Equal(
            "USAGE: The argument 'sheet' applies only to Excel (.xlsx) files.",
            await client.ErrorAsync("import_file", new() { ["table"] = "t", ["name"] = "out/readings.csv", ["sheet"] = "Data" }, Ct));
        Assert.StartsWith("USAGE: '1bad' is not a valid workspace table name.", await client.ErrorAsync("import_file", new() { ["table"] = "1bad", ["name"] = "out/readings.csv" }, Ct), StringComparison.Ordinal);
        Assert.Equal(
            "USAGE: localmcp.workspace.import_file(table, name): '../x.csv' must not contain '..'; name a file in the run folder.",
            await client.ErrorAsync("import_file", new() { ["table"] = "t", ["name"] = "../x.csv" }, Ct));
        Assert.Equal(
            "USAGE: localmcp.workspace.import_file(table, name, replace, sheet): replace must be True or False.",
            await client.ErrorAsync("import_file", new() { ["table"] = "t", ["name"] = "out/readings.csv", ["replace"] = "yes" }, Ct));
        Assert.Single(_host.Calls, c => c.Method == "import_file" && (string)c.Values[0]! == "readings");
    }

    [Fact]
    public async Task Disposing_cancels_a_host_call_in_progress_and_closes_the_pipe()
    {
        var client = await ConnectAsync();
        await using (client)
        {
            await client.SendAsync(new JsonObject { ["id"] = 1, ["method"] = "open", ["profile"] = "slow" }, Ct);
            while (!_host.Calls.Any(c => c.Method == "open"))
            {
                await Task.Delay(10, Ct);
            }

            await _bridge.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Null(await client.ReadAsync(Ct));
        }

        await AssertCannotConnectAsync();
        await _bridge.DisposeAsync();
    }

    [Fact]
    public async Task The_service_module_registers_the_factory()
    {
        await using var server = await TestServer.StartAsync();
        Assert.IsType<PythonHostBridgeFactory>(server.Services.GetRequiredService<IPythonHostBridgeFactory>());
    }

    [Fact]
    public async Task A_missing_run_folder_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => BridgeFixture.Factory().StartAsync(_host, Path.Combine(_runFolder, "nope"), [], Ct));
    }

    private async Task<BridgeTestClient> ConnectAsync()
    {
        var (client, welcome) = await BridgeTestClient.HelloAsync(_bridge.PipeName, _bridge.Token, Ct);
        Assert.NotNull(welcome);
        return client;
    }

    private async Task AssertCannotConnectAsync()
    {
        var error = await Record.ExceptionAsync(async () =>
        {
            await using var other = await BridgeTestClient.ConnectAsync(_bridge.PipeName, Short, Ct);
        });
        Assert.True(error is TimeoutException or IOException or UnauthorizedAccessException, error?.ToString() ?? "connected");
    }
}
