using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>Remote writes end to end (PLAN 7e): db_exec waits, then is pending for a retry; a script's write gets the short window.</summary>
public sealed class RemoteWriteRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Delete(int id = 1) =>
        Args(("profile", "sales"), ("sql", "delete from t where id = ?"), ("params", JsonDocument.Parse($"[{id}]").RootElement));

    private static async Task<(PolicyHarness Harness, ManualApprovalService Approvals, PendingWriteApprovals Pending)> StartAsync(WriteMode mode = WriteMode.Allow)
    {
        var approvals = new ManualApprovalService();
        var harness = await PolicyHarness.StartAsync(
            [TestProfiles.Sqlite("sales", writeMode: mode)],
            services => services.AddSingleton<IApprovalService>(approvals));
        harness.Server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(1, 2));
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        return (harness, approvals, harness.Server.Services.GetRequiredService<PendingWriteApprovals>());
    }

    [Fact]
    public async Task Db_exec_is_pending_then_an_identical_retry_from_another_session_runs_once_after_allow()
    {
        var (harness, approvals, pending) = await StartAsync();
        await using var _ = harness;
        var first = await harness.RemoteAsync(Ct);

        var call = first.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct); // the prompt opens just after the wait starts
        var prompt = Assert.Single(approvals.Open);
        Assert.True(prompt.Request.RunsOnRetry);
        Assert.Equal(harness.Server.Time.GetUtcNow() + TimeSpan.FromMinutes(10), prompt.Request.Deadline);
        Assert.Equal(ClientOrigin.Remote, prompt.Request.Origin);

        // The client's 25-second cap leaves a 20-second wait.
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        var message = Error(await call, "APPROVAL_PENDING");
        Assert.Contains("call db_exec again with exactly the same profile, sql and params", message, StringComparison.Ordinal);
        Assert.Empty(harness.Server.Runner.Requests);
        Assert.False(prompt.IsClosed);

        prompt.Allow();
        await WaitUntilAsync(() => pending.OpenPrompts == 0, Ct);

        // Cloud clients change MCP sessions; the approval belongs to the client.
        var second = await harness.RemoteAsync(Ct);
        Success(await second.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct));
        Assert.Single(harness.Server.Runner.Requests);
        Assert.Single(approvals.Prompts);

        var entries = harness.Server.Activity.Entries.Where(e => e.Tool == "db_exec").ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal((ErrorCode?)ErrorCode.ApprovalPending, entries[0].Error);
        Assert.Equal(message, entries[0].Message);
        Assert.Equal(ClientOrigin.Remote, entries[0].Origin);
        Assert.Null(entries[1].Error);
        Assert.Equal(RemoteApprovalNotes.ApprovedOnRetry, entries[1].Message);
        Assert.Equal(1, entries[1].RowCount);
    }

    [Fact]
    public async Task An_answer_inside_the_wait_runs_at_once_and_is_logged_as_approved()
    {
        var (harness, approvals, pending) = await StartAsync(WriteMode.Ask);
        await using var _ = harness;
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct); // the prompt opens just after the wait starts
        Assert.Single(approvals.Open).Allow();

        Success(await call);
        Assert.Equal(RemoteApprovalNotes.Approved, harness.Server.Activity.Entries.Single(e => e.Tool == "db_exec").Message);
    }

    [Fact]
    public async Task A_retry_after_the_profile_stops_writes_is_refused_even_though_allowed()
    {
        var (harness, approvals, pending) = await StartAsync(WriteMode.Ask);
        await using var _ = harness;
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct); // the prompt opens just after the wait starts
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Error(await call, "APPROVAL_PENDING");
        Assert.Single(approvals.Prompts).Allow();
        await WaitUntilAsync(() => pending.OpenPrompts == 0, Ct);

        var profile = (await harness.Server.Profiles.FindAsync("sales", Ct))!;
        await harness.Server.Profiles.SaveAsync(profile with { WriteMode = WriteMode.Never }, Ct);

        Error(await remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct), "WRITE_NOT_ALLOWED");
        Assert.Empty(harness.Server.Runner.Requests);
    }

    [Fact]
    public async Task Taking_writes_away_closes_the_pending_prompt_and_the_retry_is_refused()
    {
        var (harness, approvals, pending) = await StartAsync();
        await using var _ = harness;
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => pending.Waiting == 1 && approvals.Open.Count == 1, Ct); // the prompt opens just after the wait starts
        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));
        Error(await call, "APPROVAL_PENDING");

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });

        var prompt = Assert.Single(approvals.Prompts);
        await WaitUntilAsync(() => prompt.IsClosed, Ct);
        Assert.True(prompt.WasCancelled);
        Assert.Equal(0, pending.Count);
        Error(await remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");
    }

    [Fact]
    public async Task A_remote_scripts_unanswered_write_is_denied_and_its_prompt_closed()
    {
        var (harness, approvals, _) = await StartAsync(WriteMode.Ask);
        await using var __ = harness;
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            string outcome;
            try
            {
                outcome = (await host.ExecAsync("sales", "delete from t where id = ?", [1L], ct)).RowsAffected.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (LocalMcpException ex)
            {
                outcome = $"{ex.Code.ToWire()}: {ex.Message}";
            }

            return new ScriptResult(JsonValue.Create(outcome), string.Empty, false, 1);
        };
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("run_js", Args(("script", "conn.exec(...)")), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        var prompt = approvals.Open.Single();
        Assert.False(prompt.Request.RunsOnRetry);
        Assert.Equal(harness.Server.Time.GetUtcNow() + TimeSpan.FromSeconds(20), prompt.Request.Deadline);
        Assert.Equal("run_js", prompt.Request.Tool);

        harness.Server.Time.Advance(TimeSpan.FromSeconds(20));

        var output = Success(await call).GetProperty("output").GetString();
        Assert.StartsWith("APPROVAL_TIMEOUT: The user did not answer the approval prompt within 20 seconds", output, StringComparison.Ordinal);
        Assert.Contains("use db_exec", output, StringComparison.Ordinal);
        Assert.True(prompt.WasCancelled);
        Assert.Empty(harness.Server.Runner.Requests);
        Assert.Equal((ErrorCode?)ErrorCode.ApprovalTimeout, harness.Server.Activity.Entries.Single(e => e.Tool == "run_js/exec").Error);
    }

    [Fact]
    public async Task A_remote_scripts_write_answered_in_time_runs_and_is_logged_as_approved()
    {
        var (harness, approvals, _) = await StartAsync(WriteMode.Ask);
        await using var __ = harness;
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
            new ScriptResult(JsonValue.Create((await host.ExecAsync("sales", "delete from t where id = ?", [1L], ct)).RowsAffected), string.Empty, false, 1);
        var remote = await harness.RemoteAsync(Ct);

        var call = remote.Client.CallToolAsync("run_js", Args(("script", "conn.exec(...)")), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        approvals.Open.Single().Allow();

        Assert.Equal(1, Success(await call).GetProperty("output").GetInt32());
        Assert.Equal(RemoteApprovalNotes.Approved, harness.Server.Activity.Entries.Single(e => e.Tool == "run_js/exec").Message);
    }

    [Fact]
    public async Task A_local_db_exec_keeps_the_two_minute_prompt_without_a_deadline()
    {
        var (harness, approvals, pending) = await StartAsync(WriteMode.Ask);
        await using var _ = harness;
        var local = await harness.LocalAsync(Ct);

        var call = local.CallToolAsync("db_exec", Delete(), cancellationToken: Ct).AsTask();
        await WaitUntilAsync(() => approvals.Open.Count == 1, Ct);
        var prompt = approvals.Open.Single();
        Assert.Null(prompt.Request.Deadline);
        Assert.False(prompt.Request.RunsOnRetry);
        Assert.Equal(ClientOrigin.Pipe, prompt.Request.Origin);

        harness.Server.Time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(call.IsCompleted);
        prompt.Allow();

        Success(await call);
        Assert.Equal(0, pending.Count);
        Assert.Null(harness.Server.Activity.Entries.Single(e => e.Tool == "db_exec").Message);
    }
}
