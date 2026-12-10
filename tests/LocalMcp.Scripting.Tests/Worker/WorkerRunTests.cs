using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using static LocalMcp.Scripting.Tests.Worker.ProbeRunner;

namespace LocalMcp.Scripting.Tests.Worker;

/// <summary>Runs through the real worker process: arguments, output, console and host calls over the IPC.</summary>
public sealed class WorkerRunTests
{
    [Fact]
    public async Task A_run_round_trips_args_output_and_console()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        JsonNode?[] args = [1, "two", new JsonObject { ["three"] = 3.5 }, null, new JsonArray(true, "ä€😀")];

        var result = await probe.RunAsync(
            Steps(Op("echo"), Op("log", ("text", "hello")), Op("log", ("text", "wörld"))),
            args: args,
            cancellationToken: ct);

        var echoed = Assert.IsType<JsonArray>(result.Output)[0]!["args"];
        Assert.True(JsonNode.DeepEquals(new JsonArray(args.Select(a => a?.DeepClone()).ToArray()), echoed), echoed?.ToJsonString());
        Assert.Equal("ä€😀", (string?)echoed![4]![1]);
        Assert.Equal("hello\nwörld\n", result.Console);
        Assert.False(result.ConsoleTruncated);
        Assert.True(result.ElapsedMs > 0);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Output_value_and_null_output()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var value = await probe.RunAsync(Steps(Op("output", ("value", new JsonObject { ["sum"] = 42, ["rows"] = new JsonArray(1, 2) }))), cancellationToken: ct);
        Assert.Equal("""{"sum":42,"rows":[1,2]}""", value.Output!.ToJsonString());

        var none = await probe.RunAsync(Steps(Op("output", ("value", null))), cancellationToken: ct);
        Assert.Null(none.Output);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Console_beyond_the_cap_is_cut_and_marked()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var limits = SmallLimits with { MaxConsoleBytes = 10 };

        var result = await probe.RunAsync(Steps(Op("log", ("text", "0123456789abcdef"))), limits: limits, cancellationToken: ct);

        Assert.True(result.ConsoleTruncated);
        Assert.Equal("0123456789", result.Console);
    }

    [Fact]
    public async Task Output_beyond_the_cap_is_LIMIT_EXCEEDED()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var limits = SmallLimits with { MaxOutputBytes = 100 };

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            probe.RunAsync(Steps(Op("output", ("value", new string('x', 200)))), limits: limits, cancellationToken: ct));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task Host_calls_reach_the_host_through_the_ipc_with_their_types()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        IReadOnlyList<object?>? seen = null;
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, p, _) =>
            {
                seen = p;
                return Task.FromResult(new QueryResult(
                    [new ColumnInfo("id", "INT8"), new ColumnInfo("total", "NUMERIC")],
                    [new JsonObject { ["id"] = 1, ["total"] = "12.50", ["doc"] = new JsonObject { ["a"] = new JsonArray(1, null) } }],
                    1,
                    false,
                    3));
            },
            OnExec = (_, _, _, _) => Task.FromResult(new ExecResult(7, 2)),
            OnTables = (_, _, _) => Task.FromResult<IReadOnlyList<TableInfo>>([new TableInfo("public", "orders", TableKind.Table), new TableInfo(null, "v", TableKind.View)]),
            OnDescribe = (_, t, _) => Task.FromResult(new TableDescription(
                "public",
                t,
                TableKind.Table,
                [new ColumnDescription("id", "bigint", false, null), new ColumnDescription("note", "text", true, "'x'::text")],
                ["id"],
                [new ForeignKeyInfo("fk", ["customer_id"], "public", "customers", ["id"])],
                [new IndexInfo("ix", ["note"], false)])),
            OnWorkspaceQuery = (_, _, _) => Task.FromResult(new QueryResult([new ColumnInfo("n", "BIGINT")], [new JsonObject { ["n"] = 5 }], 1, true, 1)),
        };

        JsonNode?[] parameters = [1, 2.5, "x", true, null, new JsonObject { ["decimal"] = "12.30" }, 9007199254740993];
        var result = await probe.RunAsync(
            Steps(
                Op("query", ("profile", "prod"), ("sql", "select ?"), ("params", new JsonArray(parameters))),
                Op("exec", ("profile", "prod"), ("sql", "update t set a = 1")),
                Op("tables", ("profile", "prod"), ("schema", "public")),
                Op("describe", ("profile", "prod"), ("table", "orders")),
                Op("workspace", ("sql", "select count(*) n from t"))),
            host,
            cancellationToken: ct);

        Assert.Equal(
            ["query:prod:select ?", "exec:prod:update t set a = 1", "tables:prod:public", "describe:prod:orders", "workspace:select count(*) n from t"],
            host.Calls);
        Assert.Equal(["Int64:1", "Double:2.5", "String:x", "Boolean:True", "null", "Decimal:12.30", "Int64:9007199254740993"], seen!.Select(Describe));

        var results = Assert.IsType<JsonArray>(result.Output);
        Assert.Equal(
            """{"columns":[{"name":"id","type":"INT8"},{"name":"total","type":"NUMERIC"}],"rows":[{"id":1,"total":"12.50","doc":{"a":[1,null]}}],"row_count":1,"truncated":false,"elapsed_ms":3}""",
            results[0]!.ToJsonString());
        Assert.Equal("""{"rows_affected":7,"elapsed_ms":2}""", results[1]!.ToJsonString());
        Assert.Equal("""[{"schema":"public","name":"orders","kind":"table"},{"schema":null,"name":"v","kind":"view"}]""", results[2]!.ToJsonString());
        Assert.Equal("orders", (string?)results[3]!["name"]);
        Assert.Equal("customers", (string?)results[3]!["foreign_keys"]![0]!["referenced_table"]);
        Assert.True((bool)results[4]!["truncated"]!);
        probe.AssertNoWorkerLeft();
    }

    private static string Describe(object? value) =>
        value is null ? "null" : $"{value.GetType().Name}:{Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)}";

    [Theory]
    [InlineData(ErrorCode.QueryError)]
    [InlineData(ErrorCode.UnknownProfile)]
    [InlineData(ErrorCode.WriteNotAllowed)]
    [InlineData(ErrorCode.ApprovalDenied)]
    [InlineData(ErrorCode.ApprovalTimeout)]
    [InlineData(ErrorCode.Timeout)]
    [InlineData(ErrorCode.Paused)]
    public async Task Host_errors_come_back_to_the_script_with_their_code(ErrorCode code)
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var host = new FakeScriptHost { OnExec = (_, _, _, _) => throw new LocalMcpException(code, "nope from host") };

        var result = await probe.RunAsync(
            Steps(Op("exec", ("profile", "p"), ("sql", "delete from t"), ("catch", true)), Op("log", ("text", "still running"))),
            host,
            cancellationToken: ct);

        var error = Assert.IsType<JsonArray>(result.Output)[0]!["error"]!;
        Assert.Equal(code.ToWire(), (string?)error["code"]);
        Assert.Equal("nope from host", (string?)error["message"]);
        Assert.Equal("still running\n", result.Console);
    }

    [Fact]
    public async Task An_uncaught_host_error_ends_the_script_with_its_code_in_the_message()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => throw new LocalMcpException(ErrorCode.QueryError, "no such column: x") };

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            probe.RunAsync(Steps(Op("query", ("profile", "p"), ("sql", "select x"))), host, cancellationToken: ct));

        Assert.Equal(ErrorCode.ScriptError, ex.Code);
        Assert.Equal("QUERY_ERROR: no such column: x", ex.Message);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task An_unexpected_host_exception_reaches_the_script_as_INTERNAL()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => throw new InvalidOperationException("secret detail") };

        var result = await probe.RunAsync(Steps(Op("query", ("profile", "p"), ("sql", "select 1"), ("catch", true))), host, cancellationToken: ct);

        var error = Assert.IsType<JsonArray>(result.Output)[0]!["error"]!;
        Assert.Equal("INTERNAL", (string?)error["code"]);
        Assert.DoesNotContain("secret detail", (string?)error["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unsupported_parameter_is_USAGE_and_never_sent()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();
        var host = new FakeScriptHost();

        var result = await probe.RunAsync(
            Steps(Op("query", ("profile", "p"), ("sql", "select ?"), ("params", new JsonArray(new JsonArray(1))), ("catch", true))),
            host,
            cancellationToken: ct);

        Assert.Equal("USAGE", (string?)Assert.IsType<JsonArray>(result.Output)[0]!["error"]!["code"]);
        Assert.Empty(host.Calls);
    }

    [Theory]
    [InlineData(ErrorCode.ScriptError, "TypeError: x is not a function")]
    [InlineData(ErrorCode.LimitExceeded, "Statement limit reached.")]
    [InlineData(ErrorCode.Timeout, "The script timed out.")]
    public async Task Engine_errors_pass_through_with_their_code_and_message(ErrorCode code, string message)
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            probe.RunAsync(Steps(Op("throw", ("code", code.ToString()), ("message", message))), cancellationToken: ct));

        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.Message);
        probe.AssertNoWorkerLeft();
    }

    [Theory]
    [InlineData(ErrorCode.ScriptError)]
    [InlineData(ErrorCode.LimitExceeded)]
    [InlineData(ErrorCode.Timeout)]
    public async Task An_engine_failure_brings_its_console_through_the_worker(ErrorCode code)
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            probe.RunAsync(Steps(Op("log", ("text", "wörld")), Op("log", ("text", "two")), Op("throw", ("code", code.ToString()), ("message", "failed"))), cancellationToken: ct));

        Assert.Equal(code, ex.Code);
        Assert.Equal("failed", ex.Message);
        Assert.Equal("""{"console":"wörld\ntwo\n","console_truncated":false}""", ex.Details!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task A_failure_console_beyond_the_cap_is_cut_by_the_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(
            Steps(Op("log", ("text", "0123456789abcdef")), Op("throw", ("code", nameof(ErrorCode.ScriptError)), ("message", "failed"))),
            limits: SmallLimits with { MaxConsoleBytes = 10 },
            cancellationToken: ct));

        Assert.Equal("""{"console":"0123456789","console_truncated":true}""", ex.Details!.ToJsonString());
    }

    [Fact]
    public async Task An_internal_engine_error_keeps_its_console_but_not_its_detail()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            probe.RunAsync(Steps(Op("log", ("text", "so far")), Op("throw", ("code", nameof(ErrorCode.Internal)), ("message", "stack trace with C:\\secret"))), cancellationToken: ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
        Assert.Equal("""{"console":"so far\n","console_truncated":false}""", ex.Details!.ToJsonString());
    }

    [Fact]
    public async Task JavaScript_failures_in_the_worker_keep_their_console()
    {
        var ct = TestContext.Current.CancellationToken;
        // A long grace, so the engine reports its own timeout (with the console) before the app would kill the worker.
        var probe = new ProbeRunner(o => o with { Engine = Scripting.Worker.WorkerEngines.JavaScript, TimeoutGrace = TimeSpan.FromSeconds(20) });
        var host = new FakeScriptHost { OnExec = (_, _, _, _) => throw new LocalMcpException(ErrorCode.ApprovalDenied, "The user denied the statement.") };
        const string before = "console.log('rows', 3);\n";

        var thrown = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(before + "throw new Error('boom');", cancellationToken: ct));
        var hostError = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(before + "open('p').exec('DELETE FROM t');", host, cancellationToken: ct));
        var timeout = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(
            before + "for (;;) {}",
            limits: SmallLimits with { Timeout = TimeSpan.FromSeconds(1), MaxStatements = long.MaxValue },
            cancellationToken: ct));
        var statements = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(
            before + "for (;;) {}",
            limits: SmallLimits with { MaxStatements = 10_000 },
            cancellationToken: ct));
        var output = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync(
            before + "output('x'.repeat(100));",
            limits: SmallLimits with { MaxOutputBytes = 50 },
            cancellationToken: ct));
        var syntax = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync("output(", cancellationToken: ct));

        Assert.Equal(
            [ErrorCode.ScriptError, ErrorCode.ScriptError, ErrorCode.Timeout, ErrorCode.LimitExceeded, ErrorCode.LimitExceeded],
            new[] { thrown, hostError, timeout, statements, output }.Select(e => e.Code));
        Assert.StartsWith("APPROVAL_DENIED:", hostError.Message, StringComparison.Ordinal);
        Assert.All(
            new[] { thrown, hostError, timeout, statements, output },
            e => Assert.Equal("""{"console":"rows 3","console_truncated":false}""", e.Details!.ToJsonString()));
        Assert.Null(syntax.Details);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task An_internal_engine_error_is_INTERNAL_with_a_generic_message()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            probe.RunAsync(Steps(Op("throw", ("code", nameof(ErrorCode.Internal)), ("message", "stack trace with C:\\secret"))), cancellationToken: ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_runs_at_once_each_get_their_own_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            probe.RunAsync(Steps(Op("echo")), args: [i], cancellationToken: ct)));

        Assert.Equal(["[{\"args\":[0]}]", "[{\"args\":[1]}]", "[{\"args\":[2]}]", "[{\"args\":[3]}]"], results.Select(r => r.Output!.ToJsonString()));
        Assert.Equal(4, probe.Started.Distinct().Count());
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task JavaScript_runs_in_the_worker_with_host_calls_over_the_pipe()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner(o => o with { Engine = Scripting.Worker.WorkerEngines.JavaScript });
        var host = new Testing.FakeScriptHost
        {
            OnQuery = (profile, sql, parameters, _) => Task.FromResult(new QueryResult(
                [new ColumnInfo("n", "INT8")],
                [new System.Text.Json.Nodes.JsonObject { ["n"] = (long)parameters[0]! * 2 }],
                1,
                false,
                1)),
        };

        var result = await probe.RunAsync(
            "const rows = open('shop').query('SELECT ? * 2 AS n', [args[0]]); console.log('rows', rows.length); output({ n: rows[0].n });",
            host,
            args: [21],
            cancellationToken: ct);

        Assert.Equal("{\"n\":42}", result.Output!.ToJsonString());
        Assert.Contains("rows 1", result.Console, StringComparison.Ordinal);
        Assert.Equal(["query:shop:SELECT ? * 2 AS n"], host.Calls);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task JavaScript_errors_from_the_worker_keep_their_codes()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner(o => o with { Engine = Scripting.Worker.WorkerEngines.JavaScript });

        var syntax = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync("output(", cancellationToken: ct));
        Assert.Equal(ErrorCode.ScriptError, syntax.Code);

        var loop = await Assert.ThrowsAsync<LocalMcpException>(
            () => probe.RunAsync("for (;;) {}", limits: ProbeRunner.SmallLimits with { Timeout = TimeSpan.FromSeconds(1) }, cancellationToken: ct));
        Assert.Equal(ErrorCode.Timeout, loop.Code);
        probe.AssertNoWorkerLeft();
    }

    [Fact]
    public async Task An_unknown_engine_is_INTERNAL()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner(o => o with { Engine = "python" });

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync("[]", cancellationToken: ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
    }

    [Fact]
    public async Task A_missing_worker_executable_is_INTERNAL()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeRunner(o => o with { ExecutablePath = Path.Combine(AppContext.BaseDirectory, "no-such-worker.exe") });

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => probe.RunAsync("[]", cancellationToken: ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("could not be started", ex.Message, StringComparison.Ordinal);
        Assert.Empty(probe.Started);
    }
}
