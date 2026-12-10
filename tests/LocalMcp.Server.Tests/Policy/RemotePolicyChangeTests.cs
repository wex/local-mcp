using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>The policy is read at every call: a change applies to a running session at its next call.</summary>
public sealed class RemotePolicyChangeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Removing_and_restoring_a_profile_applies_at_the_next_call()
    {
        await using var harness = await PolicyHarness.StartAsync();
        harness.Server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);
        var query = Args(("profile", "sales"), ("sql", "select 1"));

        Success(await remote.Client.CallToolAsync("db_query", query, cancellationToken: Ct));

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["payroll"] });
        Error(await remote.Client.CallToolAsync("db_query", query, cancellationToken: Ct), "UNKNOWN_PROFILE");
        var listed = Success(await remote.Client.CallToolAsync("list_profiles", cancellationToken: Ct));
        Assert.Equal("payroll", Assert.Single(listed.GetProperty("profiles").EnumerateArray()).GetProperty("name").GetString());

        await harness.Policies.RemoveAsync(PolicyHarness.Principal, Ct);
        Error(await remote.Client.CallToolAsync("db_query", query, cancellationToken: Ct), "UNKNOWN_PROFILE");

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        Success(await remote.Client.CallToolAsync("db_query", query, cancellationToken: Ct));
        Assert.Equal(2, harness.Server.Runner.Requests.Count);
    }

    [Fact]
    public async Task Changed_caps_apply_at_the_next_call()
    {
        await using var harness = await PolicyHarness.StartAsync();
        harness.Server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], MaxRows = 100 });
        var remote = await harness.RemoteAsync(Ct);
        var query = Args(("profile", "sales"), ("sql", "select 1"));

        Success(await remote.Client.CallToolAsync("db_query", query, cancellationToken: Ct));
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"], MaxRows = 10 });
        Success(await remote.Client.CallToolAsync("db_query", query, cancellationToken: Ct));

        Assert.Equal([100, 10], harness.Server.Runner.Requests.Select(r => r.Limits!.MaxRows));
    }

    [Fact]
    public async Task A_running_script_meets_a_changed_policy_at_its_next_host_call()
    {
        await using var harness = await PolicyHarness.StartAsync();
        harness.Server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            await host.QueryAsync("sales", "select 1", [], ct);
            await harness.SetPolicyAsync(ClientPolicy.RemoteDefault);
            await host.QueryAsync("sales", "select 2", [], ct);
            return new ScriptResult(null, string.Empty, false, 1);
        };
        var remote = await harness.RemoteAsync(Ct);

        Error(await remote.Client.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct), "UNKNOWN_PROFILE");

        Assert.Equal(["select 1"], harness.Server.Runner.Requests.Select(r => r.Sql));
        Assert.Equal(
            [null, ErrorCode.UnknownProfile],
            harness.Server.Activity.Entries.Where(e => e.Tool == "run_js/query").Select(e => e.Error));
    }

    [Fact]
    public async Task Activity_entries_of_a_remote_session_carry_its_origin_and_label()
    {
        await using var harness = await PolicyHarness.StartAsync();
        harness.Server.Runner.OnQuery = (_, _) => Task.FromResult(Samples.QueryResult());
        harness.Server.Scripts.OnRun = async (_, host, ct) =>
        {
            await host.QueryAsync("sales", "select 1", [], ct);
            return new ScriptResult(null, string.Empty, false, 1);
        };
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        Success(await remote.Client.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct));
        Error(await remote.Client.CallToolAsync("db_query", Args(("profile", "sales"), ("sql", 5)), cancellationToken: Ct), "USAGE");
        Success(await local.CallToolAsync("run_js", Args(("script", "x")), cancellationToken: Ct));

        var entries = harness.Server.Activity.Entries;
        Assert.Equal(5, entries.Count);
        var remoteEntries = entries.Where(e => e.SessionId == remote.Session.SessionId).ToList();
        Assert.Equal(["run_js/query", "run_js", "db_query"], remoteEntries.Select(e => e.Tool));
        Assert.All(remoteEntries, e => Assert.Equal(ClientOrigin.Remote, e.Origin));
        Assert.All(remoteEntries, e => Assert.Equal("cloud-agent", e.Client));
        Assert.All(entries.Except(remoteEntries), e => Assert.Equal(ClientOrigin.Pipe, e.Origin));
    }

    [Fact]
    public async Task Saved_scripts_naming_a_hidden_profile_are_unknown_to_a_remote_session()
    {
        await using var harness = await PolicyHarness.StartAsync();
        harness.Server.Scripts.OnRun = (_, _, _) => Task.FromResult(new ScriptResult(null, string.Empty, false, 1));
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "sales_report", Source = "const c = open('sales');" }, Ct);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "salaries", Source = "const c = open('PAYROLL');" }, Ct);
        await harness.Server.Library.SaveAsync(
            new SavedScript { Name = "by_name", Source = "open(args[0])", Parameters = [new ScriptParameter("profile", "Use payroll for salaries")] },
            Ct);
        await harness.Server.Library.SaveAsync(new SavedScript { Name = "generic", Source = "output(1)" }, Ct);
        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        static List<string> Names(JsonElement list) => list.GetProperty("scripts").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();

        Assert.Equal(["by_name", "generic", "salaries", "sales_report"], Names(Success(await local.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));
        Assert.Equal(["generic", "sales_report"], Names(Success(await remote.Client.CallToolAsync("list_saved_scripts", cancellationToken: Ct))));

        var hidden = Error(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "salaries")), cancellationToken: Ct), "USAGE");
        var missing = Error(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "nosuch")), cancellationToken: Ct), "USAGE");
        Assert.Equal(missing.Replace("nosuch", "X", StringComparison.Ordinal), hidden.Replace("salaries", "X", StringComparison.Ordinal));
        Success(await remote.Client.CallToolAsync("run_saved_script", Args(("name", "sales_report")), cancellationToken: Ct));
        Success(await local.CallToolAsync("run_saved_script", Args(("name", "salaries")), cancellationToken: Ct));

        // The hidden script's entry records only the name asked for, as for a missing one.
        var entry = harness.Server.Activity.Entries.First(e => e.Tool == "run_saved_script" && e.SessionId == remote.Session.SessionId);
        Assert.Null(entry.Statement);
    }
}
