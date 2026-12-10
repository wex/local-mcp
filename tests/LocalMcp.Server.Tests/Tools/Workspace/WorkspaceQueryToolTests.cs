using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceQueryToolTests
{
    private sealed record QueryCall(string SessionId, string Sql, IReadOnlyList<object?> Parameters, RequestedLimits? Limits);

    private static List<QueryCall> Record(TestServer server, bool truncated = false)
    {
        var calls = new List<QueryCall>();
        server.Workspaces.Configure = ws => ws.OnQuery = (sql, parameters, limits, _) =>
        {
            lock (calls)
            {
                calls.Add(new QueryCall(ws.SessionId, sql, parameters, limits));
            }

            return Task.FromResult(Samples.QueryResult(truncated));
        };
        return calls;
    }

    [Fact]
    public async Task Returns_the_SPEC_6_result_shape_from_the_sessions_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var calls = Record(server);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync(
            "workspace_query",
            Args(("sql", "select id, total from orders where total > ?"), ("params", JsonDocument.Parse("[1.5, true]").RootElement)),
            cancellationToken: ct));

        Assert.Equal(
            """{"columns":[{"name":"id","type":"BIGINT"},{"name":"total","type":"DECIMAL(18,4)"}],"rows":[{"id":1,"total":"10.5000"},{"id":2,"total":null}],"row_count":2,"truncated":false,"elapsed_ms":7}""",
            json.GetRawText());

        var call = Assert.Single(calls);
        Assert.Equal("select id, total from orders where total > ?", call.Sql);
        Assert.Equal<object?>([1.5m, true], call.Parameters);
        Assert.Null(call.Limits);
        Assert.Equal(Assert.Single(server.Activity.Entries).SessionId, call.SessionId);
    }

    [Fact]
    public async Task Limit_arguments_map_to_RequestedLimits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var calls = Record(server);
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("workspace_query", Args(("sql", "select 1"), ("max_rows", 10), ("max_bytes", 2048), ("timeout_seconds", 5)), cancellationToken: ct));
        Success(await client.CallToolAsync("workspace_query", Args(("sql", "select 1"), ("timeout_seconds", 3)), cancellationToken: ct));

        Assert.Equal(new RequestedLimits(10, 2048, TimeSpan.FromSeconds(5)), calls[0].Limits);
        Assert.Equal(new RequestedLimits(Timeout: TimeSpan.FromSeconds(3)), calls[1].Limits);
    }

    [Fact]
    public async Task Truncated_result_points_at_workspace_export()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Record(server, truncated: true);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_query", Args(("sql", "select * from orders")), cancellationToken: ct));

        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Contains("workspace_export", json.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("max_rows", 0)]
    [InlineData("max_bytes", -5)]
    [InlineData("timeout_seconds", -1)]
    public async Task Non_positive_limit_is_USAGE(string name, int value)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var calls = Record(server);
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_query", Args(("sql", "select 1"), (name, value)), cancellationToken: ct), "USAGE");

        Assert.Contains(name, message, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Missing_sql_or_bad_params_are_USAGE()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var calls = Record(server);
        var client = await server.ConnectAsync("x", ct);

        Assert.Equal("The argument 'sql' is required.", Error(await client.CallToolAsync("workspace_query", Args(("max_rows", 1)), cancellationToken: ct), "USAGE"));
        Assert.Equal("The argument 'sql' is required.", Error(await client.CallToolAsync("workspace_query", Args(("sql", "")), cancellationToken: ct), "USAGE"));
        Assert.Contains("params[0] is an array", Error(await client.CallToolAsync("workspace_query", Args(("sql", "select ?"), ("params", JsonDocument.Parse("[[1]]").RootElement)), cancellationToken: ct), "USAGE"), StringComparison.Ordinal);

        Assert.Empty(calls);
        Assert.Equal(3, server.Activity.Entries.Count);
    }

    [Fact]
    public async Task Activity_entry_records_sql_params_and_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Record(server);
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync("workspace_query", Args(("sql", "select * from orders where id = ?"), ("params", JsonDocument.Parse("[\"a\"]").RootElement)), cancellationToken: ct));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("workspace_query", entry.Tool);
        Assert.Null(entry.Profile);
        Assert.Equal("select * from orders where id = ?", entry.Statement);
        Assert.Null(entry.ArgumentsJson);
        Assert.Equal("[\"a\"]", entry.ParametersJson);
        Assert.Equal(2, entry.RowCount);
    }
}
