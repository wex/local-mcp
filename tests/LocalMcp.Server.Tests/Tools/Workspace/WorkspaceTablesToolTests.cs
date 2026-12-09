using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceTablesToolTests
{
    [Fact]
    public async Task Lists_tables_with_columns_and_row_counts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Workspaces.Configure = ws => ws.OnListTables = _ => Task.FromResult<IReadOnlyList<WorkspaceTableInfo>>(
            [Samples.Orders(1234), new WorkspaceTableInfo("empty", [new ColumnInfo("x", "VARCHAR")], 0)]);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_tables", cancellationToken: ct));

        Assert.Equal(
            """{"tables":[{"name":"orders","columns":[{"name":"id","type":"BIGINT"},{"name":"total","type":"DECIMAL(18,4)"}],"row_count":1234},{"name":"empty","columns":[{"name":"x","type":"VARCHAR"}],"row_count":0}]}""",
            json.GetRawText());
        Assert.Equal(2, server.Activity.Entries.Single().RowCount);
    }

    [Fact]
    public async Task Empty_workspace_gives_an_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Workspaces.Configure = ws => ws.OnListTables = _ => Task.FromResult<IReadOnlyList<WorkspaceTableInfo>>([]);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_tables", cancellationToken: ct));

        Assert.Empty(json.GetProperty("tables").EnumerateArray());
    }

    [Fact]
    public async Task Each_session_gets_its_own_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var seen = new ConcurrentQueue<string>();
        server.Workspaces.Configure = ws => ws.OnListTables = _ =>
        {
            seen.Enqueue(ws.SessionId);
            return Task.FromResult<IReadOnlyList<WorkspaceTableInfo>>([]);
        };
        var first = await server.ConnectAsync("first", ct);
        var second = await server.ConnectAsync("second", ct);

        Success(await first.CallToolAsync("workspace_tables", cancellationToken: ct));
        Success(await second.CallToolAsync("workspace_tables", cancellationToken: ct));
        Success(await first.CallToolAsync("workspace_tables", cancellationToken: ct));

        var entries = server.Activity.Entries;
        Assert.Equal(entries.Select(e => e.SessionId), seen);
        Assert.Equal(entries[0].SessionId, entries[2].SessionId);
        Assert.NotEqual(entries[0].SessionId, entries[1].SessionId);
    }
}
