using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tests.Tools.Workspace;
using LocalMcp.Testing;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Policy;

/// <summary>
/// SPEC 7.4 (WP 6B): a remote client lists, opens and replaces only the saved workspaces whose
/// tables all came from profiles on its allowlist; anything else is unknown to it.
/// </summary>
public sealed class RemoteSavedWorkspaceTests
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PolicyHarness Harness, Profile Sales, Profile Payroll)> StartAsync(ClientPolicy policy)
    {
        var sales = TestProfiles.Sqlite("sales");
        var payroll = TestProfiles.Sqlite("payroll");
        var harness = await PolicyHarness.StartAsync([sales, payroll]);
        var store = harness.Server.Workspaces.SavedStore;
        var s = new SourceProfile(sales.Id, "sales");
        var p = new SourceProfile(payroll.Id, "payroll");
        store.Add(Workspace("sales_only", ["orders", "stats.daily"], new TableSource("orders", [s], false), new TableSource("stats.daily", [s], false)));
        store.Add(Workspace("mixed", ["orders", "salaries"], new TableSource("orders", [s], false), new TableSource("salaries", [p], false)));
        store.Add(Workspace("imported", ["csv"], new TableSource("csv", [], true)));
        store.Add(Workspace("derived", ["orders", "summary"], new TableSource("orders", [s], false), new TableSource("summary", [s], true)));
        store.Add(Workspace("no_record", ["t"]));
        store.Add(Workspace("partly_recorded", ["orders", "other"], new TableSource("orders", [s], false)));
        store.Add(Workspace("renamed_profile", ["orders"], new TableSource("orders", [new SourceProfile(sales.Id, "crm_before_rename")], false)));
        store.Add(Workspace("deleted_profile", ["orders"], new TableSource("orders", [new SourceProfile(Guid.NewGuid(), "sales")], false)));
        store.Add(new SavedWorkspaceInfo("broken", 10, [], Saved, "Not a DuckDB database file."));
        harness.Server.Workspaces.OnOpen = (_, source, _, _) => Task.FromResult(new WorkspaceOpenResult([Samples.Orders(2) with { Name = source.Name! }], 1));
        harness.Server.Workspaces.OnSave = (_, target, _, _) => Task.FromResult(new WorkspaceSaveResult([Samples.Orders(2)], 4096, 1));
        await harness.SetPolicyAsync(policy);
        return (harness, sales, payroll);
    }

    private static SavedWorkspaceInfo Workspace(string name, IReadOnlyList<string> tables, params TableSource[] sources) =>
        new(name, 4096, tables, Saved) { Sources = sources };

    private static List<string?> Names(System.Text.Json.JsonElement listing) =>
        listing.GetProperty("workspaces").EnumerateArray().Select(w => w.GetProperty("name").GetString()).ToList();

    [Fact]
    public async Task A_remote_client_lists_only_saved_workspaces_from_its_profiles()
    {
        var (harness, _, _) = await StartAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        await using var owned = harness;
        var remote = await harness.RemoteAsync(Ct);
        var local = await harness.LocalAsync(Ct);

        var listing = Success(await remote.Client.CallToolAsync("list_saved_workspaces", cancellationToken: Ct));

        // A renamed profile is matched by id; a deleted one (even if its old name is allowed) is not.
        Assert.Equal(["renamed_profile", "sales_only"], Names(listing));
        Assert.Equal(8192, listing.GetProperty("total_bytes").GetInt64());
        var entry = listing.GetProperty("workspaces")[1];
        Assert.Equal(["sales"], entry.GetProperty("source_profiles").EnumerateArray().Select(e => e.GetString()));
        Assert.False(entry.TryGetProperty("unknown_origin", out _));
        Assert.Equal("sales", listing.GetProperty("workspaces")[0].GetProperty("source_profiles")[0].GetString());
        Assert.DoesNotContain("payroll", listing.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // A local session sees everything, with where it came from.
        var all = Success(await local.CallToolAsync("list_saved_workspaces", cancellationToken: Ct));
        Assert.Equal(9, Names(all).Count);
        var mixed = all.GetProperty("workspaces").EnumerateArray().Single(w => w.GetProperty("name").GetString() == "mixed");
        Assert.Equal(["payroll", "sales"], mixed.GetProperty("source_profiles").EnumerateArray().Select(e => e.GetString()));
        var imported = all.GetProperty("workspaces").EnumerateArray().Single(w => w.GetProperty("name").GetString() == "imported");
        Assert.True(imported.GetProperty("unknown_origin").GetBoolean());
    }

    [Fact]
    public async Task A_remote_client_opens_an_allowed_saved_workspace_and_no_other()
    {
        var (harness, _, _) = await StartAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        await using var owned = harness;
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("workspace_open", Args(("name", "sales_only")), cancellationToken: Ct));
        Success(await remote.Client.CallToolAsync("workspace_open", Args(("name", "RENAMED_PROFILE")), cancellationToken: Ct));

        // Refused exactly as a missing one: a profile outside the allowlist, rows of unknown
        // origin (a file, a table created with SQL, no record), a deleted profile, a broken file.
        var missing = Error(await remote.Client.CallToolAsync("workspace_open", Args(("name", "nosuch")), cancellationToken: Ct), "USAGE");
        foreach (var name in new[] { "mixed", "imported", "derived", "no_record", "partly_recorded", "deleted_profile", "broken" })
        {
            var refused = Error(await remote.Client.CallToolAsync("workspace_open", Args(("name", name)), cancellationToken: Ct), "USAGE");
            Assert.Equal(missing.Replace("nosuch", name, StringComparison.Ordinal), refused);
        }

        // A local session opens any of them.
        var local = await harness.LocalAsync(Ct);
        Success(await local.CallToolAsync("workspace_open", Args(("name", "mixed")), cancellationToken: Ct));
        Success(await local.CallToolAsync("workspace_open", Args(("name", "imported")), cancellationToken: Ct));
    }

    [Fact]
    public async Task Widening_the_allowlist_opens_more_and_disabling_a_profile_closes_it()
    {
        var (harness, sales, _) = await StartAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        await using var owned = harness;
        var remote = await harness.RemoteAsync(Ct);
        Error(await remote.Client.CallToolAsync("workspace_open", Args(("name", "mixed")), cancellationToken: Ct), "USAGE");

        await harness.SetPolicyAsync(new ClientPolicy { AllowedProfiles = ["sales", "PAYROLL"] });
        Success(await remote.Client.CallToolAsync("workspace_open", Args(("name", "mixed")), cancellationToken: Ct));
        Assert.Contains("mixed", Names(Success(await remote.Client.CallToolAsync("list_saved_workspaces", cancellationToken: Ct))));

        await harness.Server.Profiles.SaveAsync(sales with { EnabledForAgents = false }, Ct);
        Error(await remote.Client.CallToolAsync("workspace_open", Args(("name", "sales_only")), cancellationToken: Ct), "USAGE");
        Assert.DoesNotContain("sales_only", Names(Success(await remote.Client.CallToolAsync("list_saved_workspaces", cancellationToken: Ct))));
    }

    [Fact]
    public async Task A_remote_client_saves_by_name_but_replaces_only_what_it_may_open()
    {
        var (harness, _, _) = await StartAsync(new ClientPolicy { AllowedProfiles = ["sales"] });
        await using var owned = harness;
        var saves = new List<string>();
        harness.Server.Workspaces.OnSave = (_, target, _, _) =>
        {
            saves.Add(target.Name!);
            return Task.FromResult(new WorkspaceSaveResult([Samples.Orders(2)], 4096, 1));
        };
        var remote = await harness.RemoteAsync(Ct);

        Success(await remote.Client.CallToolAsync("workspace_save", Args(("name", "new_one")), cancellationToken: Ct));
        Success(await remote.Client.CallToolAsync("workspace_save", Args(("name", "sales_only"), ("overwrite", true)), cancellationToken: Ct));
        var refused = Error(await remote.Client.CallToolAsync("workspace_save", Args(("name", "mixed"), ("overwrite", true)), cancellationToken: Ct), "NOT_ALLOWED_FOR_CLIENT");

        Assert.Contains("may not replace", refused, StringComparison.Ordinal);
        Assert.Equal(["new_one", "sales_only"], saves);
    }

    [Fact]
    public async Task The_default_policy_lists_no_saved_workspace()
    {
        var (harness, _, _) = await StartAsync(ClientPolicy.RemoteDefault);
        await using var owned = harness;
        var remote = await harness.RemoteAsync(Ct);

        Assert.Empty(Names(Success(await remote.Client.CallToolAsync("list_saved_workspaces", cancellationToken: Ct))));
        Error(await remote.Client.CallToolAsync("workspace_open", Args(("name", "sales_only")), cancellationToken: Ct), "USAGE");
    }
}
