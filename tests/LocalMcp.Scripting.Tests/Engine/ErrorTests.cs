using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using static LocalMcp.Scripting.Tests.Engine.EngineTestKit;

namespace LocalMcp.Scripting.Tests.Engine;

/// <summary>Host errors, script errors and cancellation.</summary>
public sealed class ErrorTests
{
    private static FakeScriptHost Denying() => new()
    {
        OnExec = (_, _, _, _) => throw new LocalMcpException(ErrorCode.ApprovalDenied, "The user denied the statement."),
        OnQuery = (_, _, _, _) => Task.FromException<QueryResult>(new LocalMcpException(ErrorCode.QueryError, "relation \"nope\" does not exist")),
    };

    [Fact]
    public async Task Host_errors_are_catchable_js_errors_with_the_wire_code()
    {
        var output = await OutputAsync(
            """
            const c = open("p");
            const seen = [];
            for (const f of [() => c.exec("DELETE FROM t"), () => c.query("SELECT * FROM nope")]) {
                try { f(); } catch (e) { seen.push({ code: e.code, message: e.message, error: e instanceof Error, name: e.name }); }
            }
            output(seen);
            """,
            Denying());

        Assert.Equal(
            """[{"code":"APPROVAL_DENIED","message":"The user denied the statement.","error":true,"name":"Error"},{"code":"QUERY_ERROR","message":"relation \"nope\" does not exist","error":true,"name":"Error"}]""",
            output);
    }

    [Fact]
    public async Task Uncaught_host_error_is_a_script_error_that_keeps_the_code()
    {
        var e = await FailAsync("const c = open('p');\nc.exec('DELETE FROM t');", Denying());

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.Equal("APPROVAL_DENIED: The user denied the statement. (line 2, column 1)", e.Message);
    }

    [Fact]
    public async Task Rethrown_host_error_keeps_the_code()
    {
        var e = await FailAsync("try { open('p').query('x') } catch (err) { console.log('failed'); throw err; }", Denying());

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.StartsWith("QUERY_ERROR: relation \"nope\" does not exist", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Syntax_error_has_line_and_column()
    {
        var e = await FailAsync("const a = 1;\nconst b = ;\n");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.Equal("SyntaxError: Unexpected token ';' (line 2, column 11)", e.Message);
    }

    [Fact]
    public async Task Uncaught_exception_has_name_message_line_and_column()
    {
        var e = await FailAsync("const rows = [];\n\n  rows[0].total.toFixed(2);");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.StartsWith("TypeError: Cannot read property 'total' of undefined", e.Message, StringComparison.Ordinal);
        Assert.EndsWith("(line 3, column 3)", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("throw new RangeError('too far')", "RangeError: too far (line 1, column 7)")]
    [InlineData("throw 'plain'", "plain")]
    [InlineData("class MyError extends Error { constructor(m) { super(m); this.name = 'MyError'; } }\nthrow new MyError('custom')", "MyError: custom (line 2, column 7)")]
    [InlineData("const e = new Error('fake'); e.code = 'NOT_A_CODE'; throw e", "Error: fake")]
    [InlineData("undeclared = 1", "ReferenceError")]
    public async Task Thrown_values_are_described(string source, string expected)
    {
        var e = await FailAsync(source);

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.StartsWith(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Describing_a_hostile_thrown_object_runs_no_script_after_the_run()
    {
        // A getter on 'message' that never returns: Jint reads it while the run's limits still apply.
        var e = await FailAsync("throw { get message() { for (;;) {} } }");

        Assert.Contains(e.Code, new[] { ErrorCode.ScriptError, ErrorCode.LimitExceeded, ErrorCode.Timeout });
    }

    [Fact]
    public async Task Unhandled_promise_rejection_fails_the_run()
    {
        var e = await FailAsync("async function main() { throw new Error('later'); }\nmain();");

        Assert.Equal(ErrorCode.ScriptError, e.Code);
        Assert.Equal("Uncaught (in promise) Error: later", e.Message);
    }

    [Fact]
    public async Task Handled_promise_rejection_does_not_fail_the_run()
    {
        var output = await OutputAsync("Promise.reject(new Error('x')).catch(e => output(e.message));");

        Assert.Equal("\"x\"", output);
    }

    [Fact]
    public async Task Host_bug_is_internal_and_not_catchable()
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => throw new InvalidOperationException("secret detail") };

        var e = await FailAsync("try { open('p').query('SELECT 1') } catch (e) { output('caught') }", host);

        Assert.Equal(ErrorCode.Internal, e.Code);
        Assert.DoesNotContain("secret", e.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(e.InnerException);
    }

    [Fact]
    public async Task Unset_fake_handler_is_internal()
    {
        var e = await FailAsync("open('p').tables()");

        Assert.Equal(ErrorCode.Internal, e.Code);
    }

    [Fact]
    public async Task Cancellation_stops_a_running_script()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        var limits = FastLimits with { Timeout = TimeSpan.FromSeconds(30), MaxStatements = long.MaxValue };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWithTokenAsync("for (;;) {}", cts.Token, limits: limits));
    }

    [Fact]
    public async Task Cancellation_stops_a_waiting_host_call()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var host = new FakeScriptHost
        {
            OnQuery = (_, _, _, _) =>
            {
                cts.CancelAfter(TimeSpan.FromMilliseconds(100));
                return new TaskCompletionSource<QueryResult>().Task; // ignores the token, never completes
            },
        };
        var limits = FastLimits with { Timeout = TimeSpan.FromSeconds(30) };

        var e = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWithTokenAsync("open('p').query('SELECT 1')", cts.Token, host, limits));

        Assert.Equal(cts.Token, e.CancellationToken);
    }

    [Fact]
    public async Task Already_cancelled_token_never_starts_the_script()
    {
        var host = new FakeScriptHost();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunWithTokenAsync("open('p').tables()", cts.Token, host));
        Assert.Empty(host.Calls);
    }

    [Fact]
    public async Task Host_cancelling_on_its_own_is_a_catchable_cancelled_error()
    {
        var host = new FakeScriptHost { OnQuery = (_, _, _, _) => Task.FromCanceled<QueryResult>(new CancellationToken(true)) };

        Assert.Equal("\"CANCELLED\"", await OutputAsync("try { open('p').query('x') } catch (e) { output(e.code) }", host));
    }

    [Fact]
    public async Task Error_stack_does_not_reveal_host_internals()
    {
        var output = await OutputAsync("try { open('p').exec('x') } catch (e) { output(String(e.stack)) }", Denying());

        Assert.NotNull(output);
        Assert.DoesNotContain("LocalMcp", output, StringComparison.Ordinal);
        Assert.DoesNotContain("System.", output, StringComparison.Ordinal);
        Assert.DoesNotContain(".cs", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_limits_are_rejected()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => RunAsync("1", limits: FastLimits with { Timeout = TimeSpan.Zero }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => RunAsync("1", limits: FastLimits with { MaxOutputBytes = 0 }));
    }

    [Fact]
    public async Task Run_args_may_contain_nulls()
    {
        Assert.Equal("[null]", await OutputAsync("output(args)", args: [(JsonNode?)null]));
    }
}
