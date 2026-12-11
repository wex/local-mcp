using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>
/// The <c>localmcp</c> package in a real Python process against the bridge and a fake host
/// (WP 10B): every function end to end, parameter conversions, HostError, output, threads, and
/// connections that must fail. Skipped, with the reason, where no Python 3.10+ is installed.
/// </summary>
public sealed class LocalMcpModuleTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _runFolder = BridgeFixture.NewRunFolder();
    private readonly BridgeTestHost _host = new();
    private IPythonHostBridge? _bridge;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_bridge is not null)
        {
            await _bridge.DisposeAsync();
        }

        BridgeFixture.DeleteRunFolder(_runFolder);
    }

    [Fact]
    public async Task Every_function_reaches_the_host_and_returns_run_js_shaped_values()
    {
        var run = await RunAsync(
            """
            import json
            import localmcp

            assert localmcp.args == ["a", 2, None, {"k": "ä"}], localmcp.args
            assert "args" in dir(localmcp)

            db = localmcp.open("Sales")
            assert db.profile == "sales", db.profile
            rows = db.query("SELECT ? truncate", [1, "x"])
            assert isinstance(rows, list) and isinstance(rows, localmcp.Rows)
            assert rows.truncated is True
            assert rows.columns == [{"name": "index", "type": "INT8"}, {"name": "type", "type": "TEXT"}, {"name": "value", "type": "TEXT"}], rows.columns
            assert rows[0] == {"index": 0, "type": "Int64", "value": "1"}, rows[0]
            assert rows[1]["type"] == "String"
            assert json.loads(json.dumps(rows)) == list(rows)
            text = db.query("SELECT unicode")
            assert text[0]["text"] == "Hyvää päivää €" and text.truncated is False

            assert db.exec("UPDATE t SET a = ? WHERE b = ?", (5, None)) == {"rows_affected": 2, "elapsed_ms": 3}
            assert db.tables()[0] == {"schema": "public", "name": "orders", "kind": "table"}
            assert db.tables("audit")[1] == {"schema": "audit", "name": "recent", "kind": "view"}
            d = db.describe("orders")
            assert d["name"] == "orders" and d["primary_key"] == ["id"] and d["columns"][1]["default"] == "'x'", d

            w = localmcp.workspace.query("SELECT ?", [2.5])
            assert w[0]["type"] == "Double" and w[0]["value"] == "2.5", w
            with open("readings.csv", "wb") as f:
                f.write(b"a\n1\n")
            info = localmcp.workspace.import_file("readings", "readings.csv", replace=True)
            assert info == {"name": "readings", "columns": [{"name": "CSV", "type": "VARCHAR"}], "row_count": 4}, info

            g = localmcp.api.get("crm", "v1/customers", query={"page": 2, "tag": ["a", "b"]}, headers={"Accept": "application/json"})
            assert g["status"] == 201 and g["headers"]["X-Rate"] == "1, 2" and g["content_type"] == "application/json", g
            assert g["json"]["method"] == "GET" and g["json"]["query"] == [["page", "2"], ["tag", "a"], ["tag", "b"]], g
            assert g["truncated"] is False and g["text"] is None
            p = localmcp.api.get("crm", "search", method="POST", body={"q": "x"})
            assert p["json"]["method"] == "POST" and p["json"]["body"] == {"q": "x"}, p
            q = localmcp.api.request("crm", "PUT", "v1/customers/7", body={"name": "Ä"})
            assert q["json"]["method"] == "PUT" and q["json"]["body"] == {"name": "Ä"}, q
            f = localmcp.api.request("crm", "POST", "form", form={"a": 1})
            assert f["json"]["form"] == [["a", "1"]] and f["json"]["body"] is None, f
            gq = localmcp.api.graphql("gh", "query Q($n: Int) { a }", {"n": 3}, "Q")
            assert gq["json"] == {"query": "query Q($n: Int) { a }", "variables": {"n": 3}, "operation_name": "Q"}, gq

            localmcp.output({"first": True})
            localmcp.output({"rows": len(rows), "text": text[0]["text"]})
            print("done")
            """,
            [JsonValue.Create("a"), JsonValue.Create(2), null, new JsonObject { ["k"] = "ä" }]);

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.Contains("done", run.Stdout, StringComparison.Ordinal);
        await _bridge!.DisposeAsync();
        Assert.Equal("""{"rows":2,"text":"Hyvää päivää €"}""", _bridge.Output!.ToJsonString(Relaxed));

        Assert.Equal(["open", "query", "query", "exec", "tables", "tables", "describe", "workspace_query", "import_file", "api_get", "api_get", "api_request", "api_request", "graphql"], _host.Calls.Select(c => c.Method));
        Assert.Equal(new object?[] { 1L, "x" }, (IReadOnlyList<object?>)_host.Calls[1].Values[2]!);
        Assert.Equal(new object?[] { 5L, null }, (IReadOnlyList<object?>)_host.Last("exec").Values[2]!);
        Assert.Equal(new object?[] { "readings", Path.Combine(_runFolder, "readings.csv"), FileFormat.Csv, true, null }, _host.Last("import_file").Values);
        var get = (ApiRequest)_host.Calls[9].Values[1]!;
        Assert.Equal("application/json", get.Headers["accept"]);
    }

    [Fact]
    public async Task Parameters_are_converted_as_documented()
    {
        var run = await RunAsync(
            """
            import datetime, decimal, uuid
            import localmcp

            db = localmcp.open("p")
            values = [
                None, True, 7, -2**63, 2**63 - 1, 1.25, "s", decimal.Decimal("12.30"),
                datetime.datetime(2026, 12, 11, 10, 30),
                datetime.datetime(2026, 12, 11, 10, 30, tzinfo=datetime.timezone(datetime.timedelta(hours=2))),
                datetime.date(2026, 12, 11), datetime.time(8, 15, 30),
                b"\x00\xff", bytearray(b"ab"), memoryview(b"c"),
                uuid.UUID("12345678-1234-5678-1234-567812345678"),
            ]
            rows = db.query("SELECT", values)
            localmcp.output([[r["type"], r["value"]] for r in rows])

            bad_cases = [
                ([2**63], "outside the 64-bit range"),
                ([float("nan")], "finite"),
                ([float("inf")], "finite"),
                ([decimal.Decimal("NaN")], "finite"),
                ([decimal.Decimal("1e40")], "outside the range"),
                ([{"a": 1}], "params[0] is a dict"),
                ([1, [1]], "params[1] is a list"),
                ([object()], "params[0] is a object"),
                ({"a": 1}, "list or tuple"),
                ("abc", "list or tuple"),
            ]
            for bad, expected in bad_cases:
                try:
                    db.query("SELECT", bad)
                except localmcp.HostError as e:
                    assert e.code == "USAGE" and expected in e.message, (bad, e)
                else:
                    raise AssertionError(bad)
            print("done")
            """);

        Assert.True(run.ExitCode == 0, run.ToString());
        await _bridge!.DisposeAsync();
        Assert.Equal(
            """[[null,null],["Boolean","True"],["Int64","7"],["Int64","-9223372036854775808"],["Int64","9223372036854775807"],["Double","1.25"],["String","s"],["Decimal","12.30"],["String","2026-12-11T10:30:00"],["String","2026-12-11T10:30:00+02:00"],["String","2026-12-11"],["String","08:15:30"],["String","AP8="],["String","YWI="],["String","Yw=="],["String","12345678-1234-5678-1234-567812345678"]]""",
            _bridge.Output!.ToJsonString(Relaxed));

        // Only the one good query reached the host; every bad one was refused before it.
        Assert.Single(_host.Calls, c => c.Method == "query");
    }

    [Fact]
    public async Task Host_errors_raise_HostError_with_the_wire_code_and_an_uncaught_one_fails_the_script()
    {
        var run = await RunAsync(
            """
            import pickle
            import localmcp

            try:
                localmcp.open("missing")
            except localmcp.HostError as e:
                assert e.code == "UNKNOWN_PROFILE", e.code
                assert e.message == "No profile named 'missing'.", e.message
                assert str(e) == "UNKNOWN_PROFILE: No profile named 'missing'.", str(e)
                copy = pickle.loads(pickle.dumps(e))
                assert (copy.code, copy.message) == (e.code, e.message)
            else:
                raise AssertionError("no error")

            db = localmcp.open("p")
            cases = [
                (lambda: db.query("fail"), "QUERY_ERROR"),
                (lambda: db.exec("deny"), "APPROVAL_DENIED"),
                (lambda: localmcp.api.get("missing", "x"), "UNKNOWN_API"),
                (lambda: localmcp.api.graphql("missing", "{ a }"), "UNKNOWN_API"),
                (lambda: localmcp.workspace.import_file("t", "../x.csv"), "USAGE"),
                (lambda: localmcp.workspace.import_file("t", "nothing.csv"), "USAGE"),
                (lambda: localmcp.open(5), "USAGE"),
                (lambda: localmcp.api.get("crm", "x", headers={"A": ["1", "2"]}), "USAGE"),
                (lambda: localmcp.open("boom"), "INTERNAL"),
            ]
            for call, code in cases:
                try:
                    call()
                except localmcp.HostError as e:
                    assert e.code == code, (code, e)
                else:
                    raise AssertionError(code)

            # The connection still works after errors.
            assert db.query("SELECT", [1])[0]["value"] == "1"
            print("caught", flush=True)
            db.exec("deny")
            """);

        Assert.True(run.ExitCode == 1, run.ToString());
        Assert.Contains("caught", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("localmcp.HostError: APPROVAL_DENIED: The user denied the statement.", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", run.Stderr + run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_refuses_values_without_a_JSON_form_and_the_last_good_call_wins()
    {
        var run = await RunAsync(
            """
            import datetime
            import localmcp

            localmcp.output([1, "ä"])
            for bad in [{"when": datetime.date(2026, 1, 1)}, float("nan"), {1, 2}, object()]:
                try:
                    localmcp.output(bad)
                except TypeError as e:
                    assert str(e).startswith("localmcp.output(value): the value cannot be sent as JSON"), str(e)
                else:
                    raise AssertionError(bad)

            try:
                localmcp.output("x" * 40000)
            except localmcp.HostError as e:
                assert e.code == "LIMIT_EXCEEDED", e
            else:
                raise AssertionError("no limit")

            try:
                localmcp.output("x" * (64 * 1024 * 1024))
            except localmcp.HostError as e:
                assert e.code == "LIMIT_EXCEEDED" and "at most 67108864 bytes can be sent" in e.message, e
            else:
                raise AssertionError("no frame limit")

            localmcp.output(None)
            localmcp.output({"last": [True, None, 1.5, 2**60]})
            print("done")
            """);

        Assert.True(run.ExitCode == 0, run.ToString());
        await _bridge!.DisposeAsync();
        Assert.Equal("""{"last":[true,null,1.5,1152921504606846976]}""", _bridge.Output!.ToJsonString());
    }

    [Fact]
    public async Task An_output_over_the_limit_keeps_the_earlier_one()
    {
        var run = await RunAsync(
            """
            import localmcp
            localmcp.output("kept")
            try:
                localmcp.output("x" * 40000)
            except localmcp.HostError as e:
                print(e.code)
            """);

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.Contains("LIMIT_EXCEEDED", run.Stdout, StringComparison.Ordinal);
        await _bridge!.DisposeAsync();
        Assert.Equal("kept", (string)_bridge.Output!);
    }

    [Fact]
    public async Task Threads_share_the_connection_safely()
    {
        var run = await RunAsync(
            """
            import threading
            import localmcp

            db = localmcp.open("p")
            errors = []

            def work(n):
                try:
                    for i in range(25):
                        rows = db.query("SELECT", [n, i, f"t{n}-{i}"])
                        values = [r["value"] for r in rows]
                        assert values == [str(n), str(i), f"t{n}-{i}"], values
                except BaseException as e:
                    errors.append(repr(e))

            threads = [threading.Thread(target=work, args=(n,)) for n in range(8)]
            for t in threads:
                t.start()
            for t in threads:
                t.join()
            assert not errors, errors
            localmcp.output(len(errors))
            print("done")
            """);

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.Equal(200, _host.Calls.Count(c => c.Method == "query"));
    }

    [Fact]
    public async Task A_subprocess_cannot_use_the_connection_and_gets_a_clear_error()
    {
        var run = await RunAsync(
            """
            import subprocess, sys
            import localmcp

            assert localmcp.open("p").profile == "p"
            child = subprocess.run(
                [sys.executable, "-c", "import localmcp; localmcp.open('p')"],
                capture_output=True, text=True, stdin=subprocess.DEVNULL)
            assert child.returncode != 0
            assert "USAGE: localmcp is not connected" in child.stderr, child.stderr
            print("done")
            """);

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.Single(_host.Calls);
    }

    [Fact]
    public async Task Outside_local_mcp_the_module_says_it_is_not_connected()
    {
        var python = PythonInterpreter.Require();
        _bridge = await BridgeFixture.Factory().StartAsync(_host, _runFolder, [], Ct);
        var run = await python.RunAsync(
            _runFolder,
            """
            import localmcp
            try:
                localmcp.args
            except localmcp.HostError as e:
                print(e.code, e.message)
            """,
            new Dictionary<string, string?> { ["PYTHONPATH"] = _bridge.ModuleDirectory },
            Ct);

        Assert.True(run.ExitCode == 0, run.ToString());
        Assert.StartsWith("USAGE localmcp is not connected", run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrong_token_is_refused_and_the_run_accepts_no_connection_after_it()
    {
        var python = PythonInterpreter.Require();
        _bridge = await BridgeFixture.Factory().StartAsync(_host, _runFolder, [], Ct);
        const string script =
            """
            import localmcp
            try:
                localmcp.open("p")
            except localmcp.HostError as e:
                print(e.code, e.message)
            """;

        var wrong = await python.RunAsync(_runFolder, script, Environment(new string('0', 64)), Ct);
        Assert.True(wrong.ExitCode == 0, wrong.ToString());
        Assert.StartsWith("CONNECTION_FAILED The local-mcp app refused the connection.", wrong.Stdout, StringComparison.Ordinal);

        var late = await python.RunAsync(_runFolder, script, Environment(_bridge.Token), Ct);
        Assert.True(late.ExitCode == 0, late.ToString());
        Assert.StartsWith("CONNECTION_FAILED", late.Stdout, StringComparison.Ordinal);
        Assert.Empty(_host.Calls);
    }

    private async Task<PythonInterpreter.Run> RunAsync(string source, IReadOnlyList<JsonNode?>? args = null)
    {
        var python = PythonInterpreter.Require();
        _bridge = await BridgeFixture.Factory().StartAsync(_host, _runFolder, args ?? [], Ct);
        return await python.RunAsync(_runFolder, source, Environment(_bridge.Token), Ct);
    }

    private Dictionary<string, string?> Environment(string token) => new()
    {
        ["LOCALMCP_PIPE"] = _bridge!.PipeName,
        ["LOCALMCP_TOKEN"] = token,
        ["PYTHONPATH"] = _bridge.ModuleDirectory,
    };
}
