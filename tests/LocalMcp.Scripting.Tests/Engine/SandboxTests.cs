using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Scripting.Tests.Engine.EngineTestKit;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>Nothing outside the host API is reachable, and runs do not affect each other.</summary>
public sealed class SandboxTests
{
    /// <summary>
    /// Every global a script sees: the ECMAScript built-ins Jint provides plus the host API.
    /// A Jint upgrade that adds a global fails this test on purpose, so it is reviewed.
    /// </summary>
    private static readonly string[] ExpectedGlobals =
    [
        "AggregateError", "Array", "ArrayBuffer", "AsyncDisposableStack", "AsyncIterator", "Atomics", "BigInt",
        "BigInt64Array", "BigUint64Array", "Boolean", "DataView", "Date", "DisposableStack", "Error", "EvalError",
        "FinalizationRegistry", "Float16Array", "Float32Array", "Float64Array", "Function", "Generator", "Infinity",
        "Int16Array", "Int32Array", "Int8Array", "Intl", "Iterator", "JSON", "Map", "Math", "NaN", "Number", "Object",
        "Promise", "Proxy", "RangeError", "ReferenceError", "Reflect", "RegExp", "Set", "SharedArrayBuffer", "String",
        "SuppressedError", "Symbol", "SyntaxError", "Temporal", "TypeError", "TypedArray", "URIError", "Uint16Array",
        "Uint32Array", "Uint8Array", "Uint8ClampedArray", "WeakMap", "WeakRef", "WeakSet", "decodeURI",
        "decodeURIComponent", "encodeURI", "encodeURIComponent", "escape", "eval", "globalThis", "isFinite", "isNaN",
        "parseFloat", "parseInt", "toString", "undefined", "unescape",

        // Host API (SPEC 9.1)
        "args", "console", "open", "output", "workspace",
    ];

    [Fact]
    public async Task Globals_are_the_builtins_and_the_host_api_only()
    {
        var output = await OutputAsync("output(Reflect.ownKeys(globalThis).map(String))");

        var globals = JsonNode.Parse(output!)!.AsArray().Select(n => (string)n!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(ExpectedGlobals.Order(StringComparer.Ordinal), globals);
    }

    [Theory]
    [InlineData("require")]
    [InlineData("process")]
    [InlineData("module")]
    [InlineData("exports")]
    [InlineData("importNamespace")]
    [InlineData("System")]
    [InlineData("clr")]
    [InlineData("host")]
    [InlineData("fetch")]
    [InlineData("XMLHttpRequest")]
    [InlineData("setTimeout")]
    [InlineData("ShadowRealm")]
    [InlineData("WebAssembly")]
    [InlineData("Deno")]
    [InlineData("Buffer")]
    public async Task Environment_and_clr_entry_points_are_absent(string name)
    {
        Assert.Equal("\"undefined\"", await OutputAsync($"output(typeof globalThis['{name}'])"));
    }

    [Theory]
    [InlineData("eval('1 + 1')")]
    [InlineData("(0, eval)('1 + 1')")]
    [InlineData("new Function('return 1')()")]
    [InlineData("Function('return 1')()")]
    [InlineData("open.constructor('return 1')()")]
    [InlineData("console.log.constructor('return globalThis')()")]
    [InlineData("(async function () {}).constructor('return 1')")]
    [InlineData("Object.getPrototypeOf(function* () {}).constructor('yield 1')")]
    [InlineData("Reflect.construct(Function, ['return 1'])()")]
    [InlineData("[].map.constructor('return 1')()")]
    public async Task Code_from_strings_cannot_be_compiled(string source)
    {
        var output = await OutputAsync($"try {{ {source}; output('compiled'); }} catch (e) {{ output(e.name + ': ' + e.message); }}");

        Assert.Equal("\"TypeError: String compilation has been disabled in engine options\"", output);
    }

    [Fact]
    public async Task Dynamic_import_is_refused_with_a_catchable_error()
    {
        var output = await OutputAsync("import('fs').then(() => output('loaded'), e => output(e.name));");

        Assert.Equal("\"TypeError\"", output);
    }

    [Fact]
    public async Task Static_import_is_a_syntax_error()
    {
        var e = await FailAsync("import fs from 'fs';");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.StartsWith("SyntaxError", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("open('p')")]
    [InlineData("open('p').query")]
    [InlineData("console")]
    [InlineData("console.log")]
    [InlineData("workspace")]
    [InlineData("output")]
    [InlineData("args")]
    public async Task Host_values_expose_no_clr_members(string expression)
    {
        var output = await OutputAsync(
            $$"""
            const v = {{expression}};
            const probes = ['GetType', 'ToString', 'Equals', 'GetHashCode', 'Target', 'Method', 'Invoke', 'DynamicInvoke', '_engine', 'Engine', 'host', '__clr__'];
            output(probes.filter(p => v[p] !== undefined));
            """);

        Assert.Equal("[]", output);
    }

    [Fact]
    public async Task Host_objects_have_exactly_the_documented_members_and_are_frozen()
    {
        var output = await OutputAsync(
            """
            const c = open('p');
            output({
                conn: Reflect.ownKeys(c),
                console: Reflect.ownKeys(console),
                workspace: Reflect.ownKeys(workspace),
                frozen: [c, console, workspace].every(Object.isFrozen),
                proto: [c, console, workspace].every(o => Object.getPrototypeOf(o) === Object.prototype),
                fnProto: [open, output, console.log, c.query].every(f => Object.getPrototypeOf(f) === Function.prototype),
                queryLength: c.query.length,
            });
            """);

        Assert.Equal(
            """{"conn":["profile","query","exec","tables","describe"],"console":["log"],"workspace":["query"],"frozen":true,"proto":true,"fnProto":true,"queryLength":2}""",
            output);
    }

    [Theory]
    [InlineData("open = () => 1")]
    [InlineData("globalThis.output = () => 1")]
    [InlineData("console.log = () => 1")]
    [InlineData("console.error = () => 1")]
    [InlineData("workspace.query = () => 1")]
    [InlineData("open('p').query = () => 1")]
    [InlineData("delete globalThis.open")]
    [InlineData("delete console.log")]
    [InlineData("Object.defineProperty(globalThis, 'console', { value: {} })")]
    [InlineData("Object.setPrototypeOf(console, {})")]
    public async Task Host_api_cannot_be_replaced(string source)
    {
        var e = await FailAsync(source);

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.StartsWith("TypeError", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redeclaring_a_host_global_is_a_syntax_error()
    {
        var e = await FailAsync("let output = 1;");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.Contains("output", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Strict_mode_is_on()
    {
        Assert.Equal("true", await OutputAsync("output((function () { return this === undefined; })())"));
    }

    [Fact]
    public async Task Prototype_pollution_does_not_reach_the_next_run()
    {
        var runner = new InProcessScriptRunner(new ScriptEngine());
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => Task.FromResult(Rows(new JsonObject { ["id"] = 1 })) };

        await runner.RunAsync(
            new ScriptRequest(
                """
                Object.prototype.polluted = 'yes';
                Array.prototype.map = () => 'hijacked';
                JSON.stringify = () => '"hijacked"';
                Function.prototype.call = () => 'hijacked';
                globalThis.leak = 'leaked';
                Object.defineProperty(Object.prototype, 'id', { set(v) { throw new Error('setter ran'); }, configurable: true });
                output(open('p').query('SELECT 1')[0].id);
                """,
                [],
                FastLimits),
            host,
            TestContext.Current.CancellationToken);

        var second = await runner.RunAsync(
            new ScriptRequest(
                "output({ polluted: ({}).polluted, map: [1].map(x => x + 1), json: JSON.stringify({a: 1}), leak: typeof leak, id: open('p').query('SELECT 1')[0].id })",
                [],
                FastLimits),
            host,
            TestContext.Current.CancellationToken);

        Assert.Equal("""{"map":[2],"json":"{\"a\":1}","leak":"undefined","id":1}""", Json(second.Output));
    }

    [Fact]
    public async Task Row_objects_are_built_without_running_script_setters()
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => Task.FromResult(Rows(new JsonObject { ["id"] = 7, ["__proto__"] = "x" })) };

        var output = await OutputAsync(
            """
            Object.defineProperty(Object.prototype, 'id', { set(v) { throw new Error('setter ran'); }, configurable: true });
            const r = open('p').query('SELECT 1')[0];
            output({ id: r.id, own: Object.keys(r), proto: Object.getPrototypeOf(r) === Object.prototype });
            """,
            host);

        Assert.Equal("""{"id":7,"own":["id","__proto__"],"proto":true}""", output);
    }

    [Fact]
    public async Task Concurrent_runs_are_isolated()
    {
        var runner = new InProcessScriptRunner();
        var tasks = Enumerable.Range(0, 8).Select(i => runner.RunAsync(
            new ScriptRequest($"globalThis.mine = {i}; let s = 0; for (let k = 0; k < 20000; k++) s += k; output(mine);", [], FastLimits),
            new FakeScriptHost(),
            TestContext.Current.CancellationToken)).ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(Enumerable.Range(0, 8).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), results.Select(r => r.Output!.ToJsonString()));
    }

    [Fact]
    public async Task Atomics_wait_cannot_block()
    {
        var output = await OutputAsync(
            "try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 100000); output('waited'); } catch (e) { output(e.name); }");

        Assert.Equal("\"TypeError\"", output);
    }

    [Fact]
    public async Task Service_module_registers_the_engine_but_not_a_runner()
    {
        var services = new ServiceCollection();
        new ScriptEngineModule().Register(services);

        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetService<ScriptEngine>());
        Assert.Null(provider.GetService<IScriptRunner>());
        await Task.CompletedTask;
    }
}
