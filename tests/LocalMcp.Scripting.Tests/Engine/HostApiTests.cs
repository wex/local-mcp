using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using static LocalMcp.Scripting.Tests.Engine.EngineTestKit;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>The SPEC 9.1 host API end to end against <see cref="FakeScriptHost"/>.</summary>
public sealed class HostApiTests
{
    [Fact]
    public async Task Spec_example_runs_end_to_end()
    {
        IReadOnlyList<object?>? seen = null;
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, p, _) =>
            {
                seen = p;
                return Task.FromResult(Rows(
                    new JsonObject { ["id"] = 1, ["total"] = "10.50" },
                    new JsonObject { ["id"] = 2, ["total"] = "4.25" }));
            },
        };

        var output = await OutputAsync(
            """
            const db = open("prod-ro");
            const rows = db.query("SELECT id, total FROM orders WHERE created >= ?", [args[0]]);
            const sum = rows.reduce((a, r) => a + Number(r.total), 0);
            output({ orders: rows.length, sum });
            """,
            host,
            [JsonValue.Create("2024-01-01")]);

        Assert.Equal("""{"orders":2,"sum":14.75}""", output);
        Assert.Equal(["query:prod-ro:SELECT id, total FROM orders WHERE created >= ?"], host.Calls);
        Assert.Equal(["2024-01-01"], seen!);
    }

    [Fact]
    public async Task Query_returns_plain_arrays_of_plain_objects_with_columns_and_truncated()
    {
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, _, _) => Task.FromResult(new QueryResult(
                [new ColumnInfo("id", "INT8"), new ColumnInfo("doc", "JSONB")],
                [new JsonObject { ["id"] = 1, ["doc"] = new JsonObject { ["tags"] = new JsonArray("a", "b") } }],
                1,
                Truncated: true,
                ElapsedMs: 3)),
        };

        var output = await OutputAsync(
            """
            const rows = open("p").query("SELECT 1");
            const r = rows[0];
            output({
                isArray: Array.isArray(rows),
                arrayProto: Object.getPrototypeOf(rows) === Array.prototype,
                rowProto: Object.getPrototypeOf(r) === Object.prototype,
                keys: Object.keys(r),
                tags: r.doc.tags.join(","),
                json: JSON.stringify(rows),
                truncated: rows.truncated,
                columns: rows.columns,
                ownKeys: Object.keys(rows),
            });
            """,
            host);

        Assert.Equal(
            """{"isArray":true,"arrayProto":true,"rowProto":true,"keys":["id","doc"],"tags":"a,b","json":"[{\"id\":1,\"doc\":{\"tags\":[\"a\",\"b\"]}}]","truncated":true,"columns":[{"name":"id","type":"INT8"},{"name":"doc","type":"JSONB"}],"ownKeys":["0"]}""",
            output);
    }

    [Fact]
    public async Task Parameters_convert_to_the_driver_types()
    {
        IReadOnlyList<object?>? seen = null;
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, p, _) =>
            {
                seen = p;
                return Task.FromResult(Rows());
            },
        };

        await RunAsync("open('p').query('SELECT ?', [null, undefined, 's', 42, -7, 1.5, true, false, 2 ** 53 - 1, 2 ** 53, 2 ** 60, -0])", host);

        Assert.Equal<object?>(
            [null, null, "s", 42L, -7L, 1.5d, true, false, 9_007_199_254_740_991L, 9_007_199_254_740_992d, 1_152_921_504_606_846_976d, 0L],
            seen!);
    }

    [Fact]
    public async Task BigInt_within_64_bits_becomes_long()
    {
        IReadOnlyList<object?>? seen = null;
        var host = new FakeScriptHost { OnQuery = (_, _, p, _) => { seen = p; return Task.FromResult(Rows()); } };

        await RunAsync("open('p').query('SELECT ?', [9007199254740993n])", host);

        Assert.Equal([9_007_199_254_740_993L], seen!);
    }

    [Theory]
    [InlineData("[{a: 1}]", "params[0] is an object")]
    [InlineData("[1, [2]]", "params[1] is an array")]
    [InlineData("[new Date()]", "params[0] is a Date")]
    [InlineData("[NaN]", "params[0] is NaN")]
    [InlineData("[Infinity]", "params[0] is Infinity")]
    [InlineData("[() => 1]", "params[0] is a function")]
    [InlineData("[Symbol('x')]", "params[0] is a symbol")]
    [InlineData("[2n ** 70n]", "params[0] is a BigInt out of the 64-bit range")]
    [InlineData("{0: 1, length: 1}", "params must be an array")]
    [InlineData("'x'", "params must be an array")]
    public async Task Bad_parameters_are_usage_errors_the_script_can_catch(string @params, string message)
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => Task.FromResult(Rows()) };

        var output = await OutputAsync(
            $$"""
            try { open('p').query('SELECT ?', {{@params}}); output('no error'); }
            catch (e) { output({ code: e.code, message: e.message, isError: e instanceof Error }); }
            """,
            host);

        var result = JsonNode.Parse(output!)!;
        Assert.Equal("USAGE", (string?)result["code"]);
        Assert.True((bool)result["isError"]!);
        Assert.Contains(message, (string?)result["message"], StringComparison.Ordinal);
        Assert.Empty(host.Calls);
    }

    [Theory]
    [InlineData("open()")]
    [InlineData("open(42)")]
    [InlineData("open('  ')")]
    [InlineData("open('p').query()")]
    [InlineData("open('p').query(1)")]
    [InlineData("open('p').describe()")]
    [InlineData("open('p').tables(5)")]
    [InlineData("workspace.query({})")]
    public async Task Bad_arguments_are_usage_errors(string call)
    {
        var output = await OutputAsync($"try {{ {call}; output('no error'); }} catch (e) {{ output(e.code); }}");

        Assert.Equal("\"USAGE\"", output);
    }

    [Fact]
    public async Task Exec_tables_describe_and_workspace_reach_the_host()
    {
        var host = new FakeScriptHost
        {
            OnExec = (_, _, p, _) => Task.FromResult(new ExecResult(p.Count + 2, 5)),
            OnTables = (_, schema, _) => Task.FromResult<IReadOnlyList<TableInfo>>(
                [new TableInfo(schema, "orders", TableKind.Table), new TableInfo(schema, "v", TableKind.View)]),
            OnDescribe = (_, table, _) => Task.FromResult(new TableDescription(
                "public",
                table,
                TableKind.Table,
                [new ColumnDescription("id", "bigint", false, null)],
                ["id"],
                [new ForeignKeyInfo("fk", ["customer_id"], "public", "customers", ["id"])],
                [new IndexInfo("orders_pkey", ["id"], true)])),
            OnWorkspaceQuery = (_, _, _) => Task.FromResult(Rows(new JsonObject { ["n"] = 3 })),
        };

        var output = await OutputAsync(
            """
            const c = open("prod");
            output({
                profile: c.profile,
                exec: c.exec("UPDATE t SET a = ?", [1]),
                tables: c.tables("sales"),
                allTables: c.tables().map(t => t.schema),
                describe: c.describe("orders"),
                ws: workspace.query("SELECT count(*) AS n FROM x")[0].n,
            });
            """,
            host);

        Assert.Equal(
            """{"profile":"prod","exec":{"rows_affected":3,"elapsed_ms":5},"tables":[{"schema":"sales","name":"orders","kind":"table"},{"schema":"sales","name":"v","kind":"view"}],"allTables":[null,null],"describe":{"schema":"public","name":"orders","kind":"table","columns":[{"name":"id","type":"bigint","nullable":false,"default":null}],"primary_key":["id"],"foreign_keys":[{"name":"fk","columns":["customer_id"],"referenced_schema":"public","referenced_table":"customers","referenced_columns":["id"]}],"indexes":[{"name":"orders_pkey","columns":["id"],"unique":true}]},"ws":3}""",
            output);
        Assert.Equal(
            ["exec:prod:UPDATE t SET a = ?", "tables:prod:sales", "tables:prod:", "describe:prod:orders", "workspace:SELECT count(*) AS n FROM x"],
            host.Calls);
    }

    [Fact]
    public async Task Args_arrive_as_plain_values()
    {
        var output = await OutputAsync(
            "output({ n: args.length, isArray: Array.isArray(args), a: args[0], b: args[1].x, c: args[2] })",
            args: [JsonValue.Create(7), new JsonObject { ["x"] = new JsonArray(1, 2) }, null]);

        Assert.Equal("""{"n":3,"isArray":true,"a":7,"b":[1,2],"c":null}""", output);
    }

    [Fact]
    public async Task Output_is_a_snapshot_and_the_last_call_wins()
    {
        Assert.Equal("""{"a":[1,2]}""", await OutputAsync("const o = { a: [1] }; output(1); o.a.push(2); output(o); o.a.push(3);"));
        Assert.Null(await OutputAsync("output({ a: 1 }); output(undefined);"));
        Assert.Null(await OutputAsync("const x = 1;"));
        Assert.Equal("\"text\"", await OutputAsync("output('text')"));
        Assert.Equal("""{"d":"2024-01-02T03:04:05.000Z","n":null}""", await OutputAsync("output({ d: new Date(Date.UTC(2024, 0, 2, 3, 4, 5)), n: NaN, f() {} })"));
    }

    [Fact]
    public async Task Output_that_cannot_be_serialised_is_a_catchable_type_error()
    {
        var output = await OutputAsync("const o = {}; o.self = o; try { output(o) } catch (e) { output(e instanceof TypeError) }");

        Assert.Equal("true", output);
    }

    [Fact]
    public async Task Too_deeply_nested_output_is_a_catchable_usage_error()
    {
        var output = await OutputAsync("let o = {}; for (let i = 0; i < 70; i++) o = { o }; try { output(o) } catch (e) { output(e.code) }");

        Assert.Equal("\"USAGE\"", output);
    }

    [Fact]
    public async Task Native_recursion_on_deep_structures_is_a_script_error_not_a_crash()
    {
        var limits = FastLimits with { MaxAllocatedBytes = 512L * 1024 * 1024 };

        foreach (var source in new[]
        {
            "let o = {}; for (let i = 0; i < 200000; i++) o = { o }; JSON.stringify(o);",
            "let o = []; for (let i = 0; i < 200000; i++) o = [o]; String(o);",
            "let p = new Proxy({}, {}); for (let i = 0; i < 200000; i++) p = new Proxy(p, {}); p.x;",
            "let f = () => 1; for (let i = 0; i < 200000; i++) f = f.bind(null); f();",
        })
        {
            var e = await FailAsync(source, limits: limits);
            Assert.Equal(ErrorCode.ScriptError, e.Code);
            Assert.StartsWith("RangeError: Maximum call stack size exceeded", e.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Console_log_is_captured_line_by_line()
    {
        var result = await RunAsync(
            """
            console.log("hello", 1, true, null, undefined);
            console.log({ a: [1, "x"] }, [1, 2], () => 1, Symbol("s"), 10n);
            console.log(new TypeError("bad"));
            console.log();
            """);

        Assert.Equal("hello 1 true null undefined\n{\"a\":[1,\"x\"]} [1,2] [Function] Symbol(s) 10\nTypeError: bad\n", result.Console);
        Assert.False(result.ConsoleTruncated);
        Assert.Null(result.Output);
    }

    [Fact]
    public async Task Console_and_output_survive_a_cyclic_object_in_console_log()
    {
        var result = await RunAsync("const o = {}; o.o = o; try { console.log(o) } catch (e) { console.log('cyclic:', e.name) }");

        Assert.Equal("cyclic: TypeError", result.Console);
    }

    [Fact]
    public async Task Host_receives_a_cancellable_token()
    {
        var token = CancellationToken.None;
        var host = new FakeScriptHost { OnQuery = (_, _, _, ct) => { token = ct; return Task.FromResult(Rows()); } };

        await RunAsync("open('p').query('SELECT 1')", host);

        Assert.True(token.CanBeCanceled);
    }

    [Fact]
    public async Task Async_host_calls_are_awaited()
    {
        var host = new FakeScriptHost
        {
            OnQuery = async (_, _, _, ct) =>
            {
                await Task.Delay(50, ct);
                return Rows(new JsonObject { ["v"] = "late" });
            },
        };

        Assert.Equal("\"late\"", await OutputAsync("output(open('p').query('SELECT 1')[0].v)", host));
    }

    [Fact]
    public async Task Async_functions_and_promises_complete_before_the_run_ends()
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => Task.FromResult(Rows(new JsonObject { ["v"] = 1 })) };

        var output = await OutputAsync(
            "async function main() { const r = await Promise.resolve(open('p').query('SELECT 1')); output(r[0].v + 1); } main();",
            host);

        Assert.Equal("2", output);
    }

    [Fact]
    public async Task Elapsed_time_is_reported()
    {
        var result = await RunAsync("let i = 0; while (i < 1000) i++;");

        Assert.True(result.ElapsedMs >= 0);
    }

    [Fact]
    public async Task Open_checks_the_profile_at_once()
    {
        var host = new FakeScriptHost
        {
            OnOpen = (name, _) => name == "shop"
                ? Task.FromResult("Shop")
                : throw new LocalMcpException(ErrorCode.UnknownProfile, $"There is no profile named '{name}'."),
        };

        var result = await RunAsync(
            "let line = 0; try { line = 1; open('typo'); line = 2; } catch (e) { output({ line, code: e.code }) }",
            host);

        Assert.Equal("{\"line\":1,\"code\":\"UNKNOWN_PROFILE\"}", Json(result.Output));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task Open_uses_the_canonical_profile_name()
    {
        var host = new FakeScriptHost
        {
            OnOpen = (_, _) => Task.FromResult("Shop"),
            OnQuery = (_, _, _, _) => Task.FromResult(new QueryResult([], [], 0, false, 0)),
        };

        await RunAsync("open('SHOP').query('SELECT 1')", host);

        Assert.Equal(["query:Shop:SELECT 1"], host.Calls);
    }
}
