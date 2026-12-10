using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>
/// A saved workspace's record of its sources tells profiles and API sources apart (PLAN 7g):
/// <see cref="SourceProfile.Kind"/> is stored, survives a restart and an open, and a record written
/// before Wave 9 reads as profiles.
/// </summary>
public sealed class SavedWorkspaceApiSourceTests
{
    private static readonly SourceProfile Sales = new(Guid.Parse("00000000-0000-4000-8000-00000000000a"), "sales");
    private static readonly SourceProfile Shop = new(Guid.Parse("00000000-0000-4000-8000-0000000000a1"), "shop", SourceKind.Api);

    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static async Task LoadAsync(IWorkspace ws, string table, SourceProfile source)
    {
        var writer = await ws.CreateTableAsync(table, [new WorkspaceColumn("id", "BIGINT")], true, source, Ct);
        await using (writer)
        {
            writer.AppendRow([1L]);
            await writer.CompleteAsync(Ct);
        }
    }

    [Fact]
    public async Task The_source_kind_survives_save_restart_open_and_a_new_save()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Shop);
        await LoadAsync(ws, "accounts", Sales);
        await ws.QueryAsync("CREATE TABLE joined AS SELECT * FROM orders UNION ALL SELECT * FROM accounts");

        await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.Saved("mixed"), false, Ct);

        var sidecar = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(fx.Manager.Saved.Directory, "mixed" + SavedWorkspaceSources.Suffix), Ct))!;
        var kinds = sidecar["tables"]!.AsArray().SelectMany(t => t!["profiles"]!.AsArray()).Select(p => (p!["name"]!.GetValue<string>(), p["kind"]!.GetValue<string>())).Distinct().ToList();
        Assert.Contains(("shop", "api"), kinds);
        Assert.Contains(("sales", "profile"), kinds);

        await using var restarted = new WorkspaceManager(fx.Paths, fx.Settings, WorkspaceEngineSettings.Default, new SqlPreparer(), fx.Pause, TimeProvider.System);
        var listed = Assert.Single(await restarted.Saved.ListAsync(Ct));
        Assert.Equal([Sales, Shop], listed.SourceProfiles);
        Assert.Equal(SourceKind.Api, listed.SourceOf("orders").Profiles.Single().Kind);
        Assert.Equal(SourceKind.Profile, listed.SourceOf("accounts").Profiles.Single().Kind);

        await restarted.OpenAsync("s2", SavedWorkspaceLocation.Saved("mixed"), false, Ct);
        await restarted.SaveAsync("s2", SavedWorkspaceLocation.Saved("again"), false, Ct);
        var again = (await restarted.Saved.ListAsync(Ct)).Single(s => s.Name == "again");
        Assert.Equal([Sales, Shop], again.SourceProfiles);
        Assert.Equal(SourceKind.Api, again.SourceOf("joined").Profiles.Single(p => p.Name == "shop").Kind);
    }

    [Fact]
    public async Task A_record_without_kinds_reads_as_profiles_and_an_unknown_kind_as_unknown_origin()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.Saved("old"), false, Ct);
        await fx.Manager.SaveAsync("s1", SavedWorkspaceLocation.Saved("future"), false, Ct);
        var dir = fx.Manager.Saved.Directory;

        // As written before Wave 9: no kind.
        var old = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "old" + SavedWorkspaceSources.Suffix), Ct))!;
        foreach (var profile in old["tables"]!.AsArray().SelectMany(t => t!["profiles"]!.AsArray()))
        {
            profile!.AsObject().Remove("kind");
        }

        await File.WriteAllTextAsync(Path.Combine(dir, "old" + SavedWorkspaceSources.Suffix), old.ToJsonString(), Ct);

        // A kind this version does not know.
        var future = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "future" + SavedWorkspaceSources.Suffix), Ct))!;
        future["tables"]![0]!["profiles"]![0]!["kind"] = "spreadsheet";
        await File.WriteAllTextAsync(Path.Combine(dir, "future" + SavedWorkspaceSources.Suffix), future.ToJsonString(), Ct);

        var list = await fx.Manager.Saved.ListAsync(Ct);
        var oldInfo = list.Single(s => s.Name == "old");
        Assert.False(oldInfo.HasUnknownOrigin);
        Assert.Equal([Sales], oldInfo.SourceProfiles);
        Assert.True(list.Single(s => s.Name == "future").HasUnknownOrigin);
    }
}
