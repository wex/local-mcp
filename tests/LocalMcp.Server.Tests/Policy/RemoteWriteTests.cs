using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>Remote clients write nothing unless their policy allows it, and then always through a prompt.</summary>
public sealed class RemoteWriteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Delete(string profile = "sales") => Args(("profile", profile), ("sql", "delete from t where id = ?"), ("params", JsonDocument.Parse("[1]").RootElement));

    private static async Task<PolicyHarness> StartAsync(WriteMode mode = WriteMode.Allow)
    {
        var harness = await PolicyHarness.StartAsync([TestProfiles.Sqlite("sales", writeMode: mode)]);
        harness.Server.Runner.OnExec = (_, _) => Task.FromResult(new ExecResult(1, 2));
        harness.Server.Runner.OnQuery = (_, _) => Task.FromResult(new QueryResult([], [], 0, false, 1));
        return harness;
    }

    /// <summary>A script that runs conn.exec (or conn.query) on 'sales' and reports what happened.</summary>
    private static void ScriptCalls(PolicyHarness harness, string method)
    {
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            string outcome;
            try
            {
                outcome = method == "exec"
                    ? (await host.ExecAsync("sales", "delete from t where id = ?", [1L], ct)).RowsAffected.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : (await host.QueryAsync("sales", "select 1", [], ct)).RowCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (LocalMcpException ex)
            {
                outcome = $"{ex.Code.ToWire()}: {ex.Message}";
            }

            return new ScriptResult(JsonValue.Create(outcome), string.Empty, false, 1);
        };
    }

    [Fact]
    public async Task Db_exec_is_refused_when_writes_were_withdrawn_after_the_list_was_built()
    {
        await using var harness = await StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        var remote = await harness.RemoteAsync(Ct);
        Assert.Contains("db_exec", await remote.ToolNamesAsync(Ct));

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var message = Error(await remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");

        Assert.Equal(SessionPolicy.WritesRefused, message);
        Assert.Empty(harness.Server.Approvals.Requests);
        Assert.Empty(harness.Server.Runner.Requests);
        var entry = Assert.Single(harness.Server.Activity.Entries);
        Assert.Equal((ErrorCode?)ErrorCode.NotAllowedForClient, entry.Error);
        Assert.Equal(ClientOrigin.Remote, entry.Origin);
        Assert.Equal("cloud-agent", entry.Client);
    }

    [Fact]
    public async Task A_local_session_still_writes_on_an_allow_profile_without_asking()
    {
        await using var harness = await StartAsync();
        var local = await harness.LocalAsync(Ct);

        Success(await local.CallToolAsync("db_exec", Delete(), cancellationToken: Ct));

        Assert.Empty(harness.Server.Approvals.Requests);
        Assert.Single(harness.Server.Runner.Requests);
    }

    [Fact]
    public async Task Writes_from_run_js_are_refused_for_a_remote_session_and_reads_still_work()
    {
        await using var harness = await StartAsync();
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);

        ScriptCalls(harness, "exec");
        var output = Success(await remote.Client.CallToolAsync("run_js", Args(("script", "conn.exec(...)")), cancellationToken: Ct));
        Assert.Equal($"NOT_ALLOWED_FOR_CLIENT: {SessionPolicy.WritesRefused}", output.GetProperty("output").GetString());

        ScriptCalls(harness, "query");
        output = Success(await remote.Client.CallToolAsync("run_js", Args(("script", "conn.query(...)")), cancellationToken: Ct));
        Assert.Equal("0", output.GetProperty("output").GetString());

        Assert.Empty(harness.Server.Approvals.Requests);
        var request = Assert.Single(harness.Server.Runner.Requests);
        Assert.Equal("select 1", request.Sql);
        var exec = harness.Server.Activity.Entries.Single(e => e.Tool == "run_js/exec");
        Assert.Equal((ErrorCode?)ErrorCode.NotAllowedForClient, exec.Error);
        Assert.Equal(ClientOrigin.Remote, exec.Origin);
    }

    [Fact]
    public async Task A_local_run_js_write_still_follows_the_profile()
    {
        await using var harness = await StartAsync();
        ScriptCalls(harness, "exec");
        var local = await harness.LocalAsync(Ct);

        var output = Success(await local.CallToolAsync("run_js", Args(("script", "conn.exec(...)")), cancellationToken: Ct));

        Assert.Equal("1", output.GetProperty("output").GetString());
        Assert.Equal(ClientOrigin.Pipe, harness.Server.Activity.Entries.Single(e => e.Tool == "run_js/exec").Origin);
    }

    [Fact]
    public async Task A_pre_approved_saved_script_cannot_write_for_a_remote_session()
    {
        await using var harness = await StartAsync(WriteMode.Ask);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "cleanup", Source = "conn.exec(...)", AllowWritesWithoutAsking = true }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        ScriptCalls(harness, "exec");
        var remote = await harness.RemoteAsync(Ct);

        var output = Success(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "cleanup")), cancellationToken: Ct));

        Assert.Equal($"NOT_ALLOWED_FOR_CLIENT: {SessionPolicy.WritesRefused}", output.GetProperty("output").GetString());
        Assert.Empty(harness.Server.Approvals.Requests);
        Assert.Empty(harness.Server.Runner.Requests);
    }

    [Fact]
    public async Task With_writes_allowed_allow_becomes_ask_and_the_prompt_says_remote()
    {
        await using var harness = await StartAsync(WriteMode.Allow);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("db_exec", Delete(), cancellationToken: Ct));

        var asked = Assert.Single(harness.Server.Approvals.Requests);
        Assert.Equal(ClientOrigin.Remote, asked.Origin);
        Assert.Equal("cloud-agent", asked.Client);
        Assert.Equal("db_exec", asked.Tool);
        Assert.Single(harness.Server.Runner.Requests);
    }

    [Fact]
    public async Task With_writes_allowed_a_saved_scripts_pre_approval_never_applies_remotely()
    {
        await using var harness = await StartAsync(WriteMode.Ask);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "cleanup", Source = "conn.exec(...)", AllowWritesWithoutAsking = true }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], AllowWrites = true });
        ScriptCalls(harness, "exec");
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        Success(await local.CallToolAsync("run_saved_script", Args(("name", "cleanup")), cancellationToken: Ct));
        Assert.Empty(harness.Server.Approvals.Requests);

        var output = Success(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "cleanup")), cancellationToken: Ct));
        Assert.Equal("1", output.GetProperty("output").GetString());
        var asked = Assert.Single(harness.Server.Approvals.Requests);
        Assert.Equal(ClientOrigin.Remote, asked.Origin);
        Assert.Equal("run_saved_script: cleanup", asked.Tool);
        var entries = harness.Server.Activity.Entries.Where(e => e.Tool == "run_saved_script/exec").ToList();
        Assert.Equal(2, entries.Count);
        Assert.Contains("Pre-approved", entries[0].Message, StringComparison.Ordinal);
        Assert.Equal(LocalMcp.Server.Approval.RemoteApprovalNotes.Approved, entries[1].Message);
    }

    [Fact]
    public async Task List_saved_scripts_reports_no_pre_approval_to_a_remote_session()
    {
        await using var harness = await StartAsync();
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "cleanup", Source = "conn.exec(...)", AllowWritesWithoutAsking = true }, Ct);
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        bool PreApproved(JsonElement list) => Assert.Single(list.GetProperty("scripts").EnumerateArray()).GetProperty("allow_writes_without_asking").GetBoolean();

        Assert.True(PreApproved(Success(await local.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));
        Assert.False(PreApproved(Success(await remote.Client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));
    }
}
