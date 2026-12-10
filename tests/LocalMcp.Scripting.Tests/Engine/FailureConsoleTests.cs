using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;
using LocalMcp.Testing;
using static LocalMcp.Scripting.Tests.Engine.EngineTestKit;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>A failed run keeps what the script logged before the failure, in <see cref="LocalMcpException.Details"/>.</summary>
public sealed class FailureConsoleTests
{
    private const string Before = "console.log('step', 1); console.log({ rows: 2 });\n";
    private const string Logged = "step 1\n{\"rows\":2}";

    private static readonly ScriptLimits TimeoutOnly = FastLimits with
    {
        Timeout = TimeSpan.FromSeconds(1),
        MaxStatements = long.MaxValue,
    };

    private static void AssertConsole(LocalMcpException e, string expected, bool truncated = false)
    {
        Assert.NotNull(e.Details);
        Assert.Equal(["console", "console_truncated"], e.Details.Select(p => p.Key));
        Assert.Equal(expected, (string?)e.Details["console"]);
        Assert.Equal(truncated, (bool)e.Details["console_truncated"]!);
        Assert.Equal((expected, truncated), ScriptFailure.ReadConsole(e));
    }

    [Fact]
    public async Task An_uncaught_exception_keeps_the_console()
    {
        var e = await FailAsync(Before + "throw new TypeError('bad row');");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.Equal("TypeError: bad row (line 2, column 7)", e.Message);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task An_uncaught_host_error_keeps_the_console()
    {
        var host = new FakeScriptHost { OnExec = (_, _, _, _) => throw new LocalMcpException(ErrorCode.ApprovalDenied, "The user denied the statement.") };

        var e = await FailAsync(Before + "open('p').exec('DELETE FROM t');", host);

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.StartsWith("APPROVAL_DENIED: The user denied the statement.", e.Message, StringComparison.Ordinal);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task An_unhandled_rejection_keeps_the_console()
    {
        var e = await FailAsync(Before + "async function main() { console.log('in main'); throw new Error('later'); }\nmain();");

        Assert.Equal("Uncaught (in promise) Error: later", e.Message);
        AssertConsole(e, Logged + "\nin main");
    }

    [Fact]
    public async Task The_timeout_keeps_the_console()
    {
        var e = await FailAsync(Before + "for (;;) {}", limits: TimeoutOnly);

        Assert.Equal(ErrorCode.Timeout, e.Code);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task The_statement_limit_keeps_the_console()
    {
        var e = await FailAsync(Before + "let i = 0; while (true) { i++; }", limits: FastLimits with { MaxStatements = 10_000 });

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task The_recursion_limit_keeps_the_console()
    {
        var e = await FailAsync(Before + "function f(n) { return f(n + 1) + 1; } f(0);");

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.Contains("recursion limit", e.Message, StringComparison.Ordinal);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task The_memory_limit_keeps_the_console()
    {
        var e = await FailAsync(Before + "let s = 'x'; while (true) s += s;", limits: FastLimits with { Timeout = TimeSpan.FromSeconds(30), MaxStatements = long.MaxValue });

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        Assert.Contains("MiB in total", e.Message, StringComparison.Ordinal);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task The_output_limit_keeps_the_console()
    {
        var e = await FailAsync(Before + "output({ big: 'x'.repeat(5000) });");

        Assert.Equal(ErrorCode.LimitExceeded, e.Code);
        AssertConsole(e, Logged);
    }

    [Fact]
    public async Task A_host_bug_keeps_the_console_but_not_the_bug()
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => throw new InvalidOperationException("secret detail") };

        var e = await FailAsync(Before + "open('p').query('SELECT 1');", host);

        Assert.Equal(ErrorCode.Internal, e.Code);
        AssertConsole(e, Logged);
        Assert.DoesNotContain("secret", e.Details!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cut_console_says_so()
    {
        var e = await FailAsync("for (let i = 0; i < 100; i++) console.log('line ' + i + ' ' + 'x'.repeat(50));\nthrow new Error('after logging');");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        var (console, truncated) = ScriptFailure.ReadConsole(e)!.Value;
        Assert.True(truncated);
        Assert.Equal(FastLimits.MaxConsoleBytes, System.Text.Encoding.UTF8.GetByteCount(console));
        Assert.StartsWith("line 0 ", console, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("throw new Error('nothing logged');")]
    [InlineData("const a = ;")]
    public async Task Without_console_output_there_are_no_details(string source)
    {
        var e = await FailAsync(source);

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.Null(e.Details);
        Assert.Null(ScriptFailure.ReadConsole(e));
    }

    [Fact]
    public async Task Cancellation_is_not_a_failure_with_details()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunWithTokenAsync(Before + "for (;;) {}", cts.Token, limits: FastLimits with { Timeout = TimeSpan.FromSeconds(30), MaxStatements = long.MaxValue }));
    }

    [Fact]
    public void Adding_the_console_keeps_the_code_message_inner_exception_and_other_details()
    {
        var inner = new InvalidOperationException("inner");
        var original = new LocalMcpException(ErrorCode.Timeout, "too slow", inner) { Details = new() { ["other"] = 1 } };

        var e = ScriptFailure.WithConsole(original, "x", truncated: true);

        Assert.Equal(ErrorCode.Timeout, e.Code);
        Assert.Equal("too slow", e.Message);
        Assert.Same(inner, e.InnerException);
        Assert.Equal("""{"other":1,"console":"x","console_truncated":true}""", e.Details!.ToJsonString());
        Assert.Equal("""{"other":1}""", original.Details!.ToJsonString());
        Assert.Same(original, ScriptFailure.WithConsole(original, string.Empty, truncated: false));
    }
}
