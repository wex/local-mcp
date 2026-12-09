using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using static LocalMcp.Scripting.Tests.Engine.EngineTestKit;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>Each limit of <see cref="ScriptLimits"/> stops a hostile script.</summary>
public sealed class LimitTests
{
    private static readonly ScriptLimits TimeoutOnly = FastLimits with
    {
        Timeout = TimeSpan.FromSeconds(1),
        MaxStatements = long.MaxValue,
    };

    [Theory]
    [InlineData("while (true) {}")]
    [InlineData("let i = 0; for (;;) { i = (i + 1) % 100; }")]
    [InlineData("function f() { f2(); } function f2() {} for (;;) f();")]
    [InlineData("'a'.repeat(30).replace(/(a+)+b/, 'x')")] // catastrophic backtracking
    public async Task Infinite_loop_hits_the_timeout(string source)
    {
        var e = await FailAsync(source, limits: TimeoutOnly);

        Assert.Equal(ErrorCode.Timeout, e.Code);
        Assert.Equal("The script ran longer than its limit of 1 s.", e.Message);
    }

    [Fact]
    public async Task Infinite_loop_inside_try_catch_finally_still_hits_the_timeout()
    {
        var e = await FailAsync("for (;;) { try { for (;;) {} } catch (e) {} finally { continue; } }", limits: TimeoutOnly);

        Assert.Equal(ErrorCode.Timeout, e.Code);
    }

    [Fact]
    public async Task A_host_call_that_never_returns_is_stopped_by_cancellation()
    {
        // Host calls are bounded app-side; the script's own clock is paused while one waits.
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => new TaskCompletionSource<QueryResult>().Task };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunWithTokenAsync("open('p').query('SELECT pg_sleep(1000)')", cts.Token, host, TimeoutOnly));
    }

    [Fact]
    public async Task Script_run_while_converting_params_keeps_its_limits()
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => Task.FromResult(Rows()) };
        const string Source = "const p = []; Object.defineProperty(p, 0, { get() { for (;;) {} } }); open('p').query('SELECT ?', p);";

        var e = await FailAsync(Source, host, TimeoutOnly);

        Assert.Equal(ErrorCode.Timeout, e.Code);
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task Time_spent_waiting_in_host_calls_does_not_count()
    {
        // 10 x 300 ms in host calls (e.g. an approval prompt) against a 1 s script limit.
        var host = new FakeScriptHost
        {
            OnQuery = async (_, _, _, ct) =>
            {
                await Task.Delay(300, ct);
                return Rows();
            },
        };

        var result = await RunAsync("for (let i = 0; i < 10; i++) open('p').query('SELECT 1'); output('done');", host, TimeoutOnly);

        Assert.Equal("\"done\"", Json(result.Output));
    }

    [Fact]
    public async Task Infinite_loop_hits_the_statement_limit()
    {
        var limits = FastLimits with { MaxStatements = 10_000, Timeout = TimeSpan.FromSeconds(30) };

        var e = await FailAsync("let i = 0; while (true) { i++; }", limits: limits);

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.Contains("10000 statements", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Statement_limit_allows_scripts_below_it()
    {
        var limits = FastLimits with { MaxStatements = 10_000 };

        var result = await RunAsync("let s = 0; for (let i = 0; i < 1000; i++) { s += i; } output(s);", limits: limits);

        Assert.Equal("499500", result.Output!.ToJsonString());
    }

    [Theory]
    [InlineData("function f(n) { return f(n + 1); } f(0);")]
    [InlineData("function f(n) { return f(n + 1); } try { f(0); } catch (e) { output('caught'); }")]
    [InlineData("function a(n) { return b(n + 1); } function b(n) { return a(n + 1); } a(0);")]
    [InlineData("const f = n => [n].map(x => f(x + 1)); f(0);")]
    [InlineData("const o = { get x() { return this.x; } }; o.x;")]
    [InlineData("class A { constructor() { new A(); } } new A();")]
    public async Task Deep_recursion_hits_the_recursion_limit(string source)
    {
        var e = await FailAsync(source);

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.Contains("recursion limit of 64", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recursion_below_the_default_limit_works_with_the_default_limits()
    {
        var result = await new LocalMcp.Scripting.Engine.InProcessScriptRunner().RunAsync(
            new ScriptRequest("function f(n) { return n === 0 ? 0 : 1 + f(n - 1); } output(f(250));", [], ScriptLimits.Default),
            new FakeScriptHost(),
            TestContext.Current.CancellationToken);

        Assert.Equal("250", result.Output!.ToJsonString());
    }

    [Theory]
    [InlineData("let s = 'x'; while (true) s += s;")]
    [InlineData("let s = 'x'; while (true) s = s + s + s;")]
    [InlineData("const a = []; while (true) a.push({ a: 1, b: 'xxxxxxxxxxxxxxxx' });")]
    [InlineData("const a = []; while (true) a.push(new Array(10000).fill(1));")]
    [InlineData("const a = new Array(1e9).fill(0);")]
    [InlineData("const m = new Map(); for (let i = 0; ; i++) m.set(i, 'v' + i);")]
    [InlineData("const a = []; for (;;) a.push('y'.repeat(1 << 20));")]
    [InlineData("const b = new ArrayBuffer(1 << 30); output(b.byteLength);")] // charged at the next statement
    [InlineData("let a = [1]; for (;;) a = a.concat(a);")]
    [InlineData("JSON.stringify(new Array(1e7).fill('abcdefgh'));")]
    public async Task Memory_blow_up_hits_the_memory_limit(string source)
    {
        var limits = FastLimits with { Timeout = TimeSpan.FromSeconds(30), MaxStatements = long.MaxValue };

        var e = await FailAsync(source, limits: limits);

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.Contains("more than 64 MiB in total", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Memory_limit_counts_allocations_not_live_memory()
    {
        // Documents a Jint limitation: garbage counts too. 200 x 2 MB of short-lived strings
        // trips a 64 MB limit although at most one string is alive at a time.
        var limits = FastLimits with { Timeout = TimeSpan.FromSeconds(30) };

        var e = await FailAsync("for (let i = 0; i < 200; i++) { const s = 'y'.repeat(1024 * 1024); }", limits: limits);

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
    }

    [Fact]
    public async Task Huge_output_is_a_limit_error_the_script_cannot_catch()
    {
        var e = await FailAsync("try { output({ big: 'x'.repeat(5000) }); } catch (e) { output('small'); }");

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.Contains("the limit is 4096 bytes", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_limit_counts_utf8_bytes()
    {
        // 1500 euro signs: 1502 characters of JSON but 4502 bytes of UTF-8.
        var e = await FailAsync("output('€'.repeat(1500))");

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.NotNull(await OutputAsync("output('€'.repeat(1300))"));
    }

    [Fact]
    public async Task Output_just_below_the_limit_is_kept()
    {
        var output = await OutputAsync("output('x'.repeat(4094))");

        Assert.Equal(4096, output!.Length);
    }

    [Fact]
    public async Task Huge_console_is_cut_and_marked_truncated()
    {
        var result = await RunAsync("for (let i = 0; i < 100000; i++) console.log('line ' + i); output('done');");

        Assert.True(result.ConsoleTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(result.Console) <= FastLimits.MaxConsoleBytes);
        Assert.StartsWith("line 0\nline 1\n", result.Console, StringComparison.Ordinal);
        Assert.Equal("\"done\"", result.Output!.ToJsonString());
    }

    [Fact]
    public async Task One_huge_console_line_is_cut_without_splitting_characters()
    {
        var result = await RunAsync("console.log('ok'); console.log('😀'.repeat(10000));");

        Assert.True(result.ConsoleTruncated);
        var bytes = Encoding.UTF8.GetByteCount(result.Console);
        Assert.InRange(bytes, FastLimits.MaxConsoleBytes - 3, FastLimits.MaxConsoleBytes);
        Assert.StartsWith("ok\n😀", result.Console, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(result.Console[^1]));
    }

    [Fact]
    public async Task Console_below_the_cap_is_not_truncated()
    {
        var result = await RunAsync("console.log('a'.repeat(1023));");

        Assert.False(result.ConsoleTruncated);
        Assert.Equal(1023, result.Console.Length);
    }

    [Fact]
    public async Task Default_limits_run_an_ordinary_script()
    {
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, _, _) => Task.FromResult(Rows(
                Enumerable.Range(0, 500).Select(i => new JsonObject { ["id"] = i, ["name"] = "customer " + i }).ToArray())),
        };

        var result = await new LocalMcp.Scripting.Engine.InProcessScriptRunner().RunAsync(
            new ScriptRequest(
                """
                const rows = open('p').query('SELECT id, name FROM customers');
                const byTen = {};
                for (const r of rows) { (byTen[Math.floor(r.id / 10)] ??= []).push(r.name); }
                output(Object.keys(byTen).length);
                """,
                [],
                ScriptLimits.Default),
            host,
            TestContext.Current.CancellationToken);

        Assert.Equal("50", result.Output!.ToJsonString());
    }
}
