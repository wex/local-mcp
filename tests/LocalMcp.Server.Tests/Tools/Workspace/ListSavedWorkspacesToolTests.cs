using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class ListSavedWorkspacesToolTests
{
    private static readonly DateTimeOffset Saved = new(2026, 11, 30, 8, 15, 0, TimeSpan.FromHours(2));

    [Fact]
    public async Task Lists_names_sizes_tables_and_dates()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var local = (await server.Profiles.ListAsync(ct)).Single();
        server.Workspaces.SavedStore.Add(new SavedWorkspaceInfo("monthly", 8192, ["orders", "stats.daily"], Saved)
        {
            Sources = [new TableSource("orders", [new SourceProfile(local.Id, local.Name)], false), new TableSource("stats.daily", [], true)],
        });
        server.Workspaces.SavedStore.Add(new SavedWorkspaceInfo("broken", 10, [], Saved, "Not a DuckDB database file."));
        var client = await server.ConnectAsync("claude-code", ct);

        var json = Success(await client.CallToolAsync("list_saved_workspaces", cancellationToken: ct));

        Assert.Equal(
            """{"workspaces":[{"name":"broken","bytes":10,"table_count":0,"tables":[],"source_profiles":[],"modified":"2026-11-30T06:15:00Z","problem":"Not a DuckDB database file."},{"name":"monthly","bytes":8192,"table_count":2,"tables":["orders","stats.daily"],"source_profiles":["local"],"unknown_origin":true,"modified":"2026-11-30T06:15:00Z"}],"total_bytes":8202}""",
            json.GetRawText());
        Assert.DoesNotContain(server.Workspaces.SavedStore.Directory, json.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("list_saved_workspaces", entry.Tool);
        Assert.Null(entry.ArgumentsJson);
        Assert.Equal(2, entry.RowCount);
    }

    [Fact]
    public async Task At_most_50_table_names_are_listed_per_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Workspaces.SavedStore.Add(new SavedWorkspaceInfo("wide", 1, Enumerable.Range(0, 120).Select(i => $"t{i}").ToList(), Saved));
        var client = await server.ConnectAsync("x", ct);

        var workspace = Success(await client.CallToolAsync("list_saved_workspaces", cancellationToken: ct)).GetProperty("workspaces")[0];

        Assert.Equal(120, workspace.GetProperty("table_count").GetInt32());
        Assert.Equal(ListSavedWorkspacesToolMax, workspace.GetProperty("tables").GetArrayLength());
    }

    [Fact]
    public async Task No_saved_workspaces_is_an_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var client = await server.ConnectAsync("x", ct);

        Assert.Equal("""{"workspaces":[],"total_bytes":0}""", Success(await client.CallToolAsync("list_saved_workspaces", cancellationToken: ct)).GetRawText());
    }

    private const int ListSavedWorkspacesToolMax = LocalMcp.Server.Tools.Workspace.ListSavedWorkspacesTool.MaxTableNames;
}
