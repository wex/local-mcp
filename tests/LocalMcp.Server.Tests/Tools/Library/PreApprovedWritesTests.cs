using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Library;

/// <summary>
/// SPEC 9.5: a saved script marked "allow writes without asking" writes on profiles in
/// <c>ask</c> mode without a prompt; <c>never</c> still refuses; nothing else gets that.
/// The fake runner stands in for the worker and calls back into the host like a script's
/// <c>conn.exec</c> would.
/// </summary>
public sealed class PreApprovedWritesTests
{
    private const string Source = "open('main').exec('update t set a = ? where id = ?', [1.5, 7])";

    private static SavedScript Writer(bool allowWritesWithoutAsking, string name = "fix-orders") => new()
    {
        Name = name,
        Description = "Fixes the orders.",
        Source = Source,
        AllowWritesWithoutAsking = allowWritesWithoutAsking,
    };

    private static async Task<TestServer> StartAsync(WriteMode mode, params SavedScript[] scripts)
    {
        var server = await TestServer.StartAsync([TestProfiles.Sqlite("Main", writeMode: mode)]);
        foreach (var s in scripts)
        {
            await server.Library.SaveAsync(s, TestContext.Current.CancellationToken);
        }

        server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(4, 1));
        server.Scripts.OnRun = ExecScript;
        return server;
    }

    private static Dictionary<string, object?> Saved(string name = "fix-orders") => Args(("name", name));

    [Fact]
    public async Task A_pre_approved_saved_script_writes_on_an_ask_profile_without_a_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: true));
        server.Approvals.Decision = ApprovalDecision.Deny; // would fail the write if it were asked
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Equal("4", json.GetProperty("output").GetRawText());
        Assert.Empty(server.Approvals.Requests);
        var exec = Assert.Single(server.Runner.Requests);
        Assert.Equal("update t set a = ? where id = ?", exec.Sql);
        Assert.Equal<object?>([1.5m, 7L], exec.Parameters);

        var entry = server.Activity.Entries[0];
        Assert.Equal("run_saved_script/exec", entry.Tool);
        Assert.Equal("main", entry.Profile);
        Assert.Equal("update t set a = ? where id = ?", entry.Statement);
        Assert.Equal(4, entry.RowCount);
        Assert.Null(entry.Error);
        Assert.Equal("Pre-approved: saved script 'fix-orders' may write without asking, so no approval prompt was shown.", entry.Message);
        Assert.Equal("run_saved_script", server.Activity.Entries[1].Tool);
    }

    [Fact]
    public async Task A_pre_approved_write_that_fails_keeps_both_the_error_and_the_note()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: true));
        server.Runner.OnExec = (_, _) => throw new LocalMcpException(ErrorCode.QueryError, "no such table: t");
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Equal("\"QUERY_ERROR\"", json.GetProperty("output").GetRawText());
        var entry = server.Activity.Entries[0];
        Assert.Equal(ErrorCode.QueryError, entry.Error);
        Assert.StartsWith("no such table: t (Pre-approved: saved script 'fix-orders'", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_marking_a_saved_script_write_shows_the_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: false));
        var client = await server.ConnectAsync("claude-desktop", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Equal("4", json.GetProperty("output").GetRawText());
        var approval = Assert.Single(server.Approvals.Requests);
        Assert.Equal("run_saved_script: fix-orders", approval.Tool);
        Assert.Equal("claude-desktop", approval.Client);
        Assert.Equal("Main", approval.Profile);
        Assert.Equal("update t set a = ? where id = ?", approval.Statement);
        Assert.Equal("[1.5,7]", approval.ParametersJson);
        Assert.Null(server.Activity.Entries[0].Message);
    }

    [Fact]
    public async Task Without_the_marking_a_denied_prompt_stops_the_write()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: false));
        server.Approvals.Decision = ApprovalDecision.Deny;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Equal("\"APPROVAL_DENIED\"", json.GetProperty("output").GetRawText());
        Assert.Single(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
    }

    [Fact]
    public async Task A_never_profile_still_refuses_a_pre_approved_script()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Never, Writer(allowWritesWithoutAsking: true));
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Equal("\"WRITE_NOT_ALLOWED\"", json.GetProperty("output").GetRawText());
        Assert.Empty(server.Approvals.Requests);
        Assert.Empty(server.Runner.Requests);
        var entry = server.Activity.Entries[0];
        Assert.Equal(ErrorCode.WriteNotAllowed, entry.Error);
        Assert.DoesNotContain("Pre-approved", entry.Message ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_allow_profile_is_unchanged_and_needs_no_note()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Allow, Writer(allowWritesWithoutAsking: true));
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Empty(server.Approvals.Requests);
        Assert.Single(server.Runner.Requests);
        Assert.Null(server.Activity.Entries[0].Message);
    }

    [Fact]
    public async Task A_pre_approved_statement_is_still_validated()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: true));
        server.Scripts.OnRun = async (_, host, token) =>
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => host.ExecAsync("main", "delete from t; delete from u", [], token));
            return new ScriptResult(ex.Code.ToWire(), string.Empty, false, 1);
        };
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Equal("\"USAGE\"", json.GetProperty("output").GetRawText());
        Assert.Empty(server.Runner.Requests);
    }

    [Fact]
    public async Task Run_js_with_the_same_source_as_a_pre_approved_script_still_asks()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: true));
        var client = await server.ConnectAsync("x", ct);

        // A pre-approved run first, in the same session: nothing carries over to run_js.
        Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));
        Assert.Empty(server.Approvals.Requests);

        Success(await client.CallToolAsync("run_js", Args(("script", Source)), cancellationToken: ct));

        var approval = Assert.Single(server.Approvals.Requests);
        Assert.Equal("run_js", approval.Tool);
        var entry = server.Activity.Entries.Single(e => e.Tool == "run_js/exec");
        Assert.Null(entry.Message);
    }

    [Fact]
    public async Task An_agent_argument_cannot_mark_a_script_as_pre_approved()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(WriteMode.Ask, Writer(allowWritesWithoutAsking: false));
        var client = await server.ConnectAsync("x", ct);

        var args = Saved();
        args["allow_writes_without_asking"] = true;
        args["pre_approved"] = true;
        await client.CallToolAsync("run_saved_script", args, cancellationToken: ct);
        await client.CallToolAsync("run_js", Args(("script", Source), ("allow_writes_without_asking", true)), cancellationToken: ct);

        Assert.Equal(["run_saved_script: fix-orders", "run_js"], server.Approvals.Requests.Select(r => r.Tool));
        Assert.DoesNotContain(server.Activity.Entries, e => e.Message?.Contains("Pre-approved", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Each_saved_script_carries_only_its_own_marking()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync(
            WriteMode.Ask,
            Writer(allowWritesWithoutAsking: true, name: "trusted"),
            Writer(allowWritesWithoutAsking: false, name: "untrusted"));
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_saved_script", Saved("trusted"), cancellationToken: ct));
        Success(await client.CallToolAsync("run_saved_script", Saved("untrusted"), cancellationToken: ct));
        Success(await client.CallToolAsync("run_saved_script", Saved("trusted"), cancellationToken: ct));

        Assert.Single(server.Approvals.Requests);
        Assert.Equal(3, server.Runner.Requests.Count);
    }

    [Fact]
    public async Task Removing_the_marking_in_the_app_applies_to_the_next_run()
    {
        var ct = TestContext.Current.CancellationToken;
        var script = Writer(allowWritesWithoutAsking: true);
        await using var server = await StartAsync(WriteMode.Ask, script);
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));
        await server.Library.SaveAsync(script with { AllowWritesWithoutAsking = false }, ct);
        Success(await client.CallToolAsync("run_saved_script", Saved(), cancellationToken: ct));

        Assert.Single(server.Approvals.Requests);
    }

    private static async Task<ScriptResult> ExecScript(ScriptRequest request, IScriptHost host, CancellationToken token)
    {
        JsonNode? output;
        try
        {
            output = (await host.ExecAsync("main", "update t set a = ? where id = ?", [1.5m, 7L], token)).RowsAffected;
        }
        catch (LocalMcpException ex)
        {
            output = ex.Code.ToWire();
        }

        return new ScriptResult(output, string.Empty, false, 1);
    }
}
