using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceLoadToolTests
{
    private static TestServerLoad Start(TestServer server, bool truncated = false)
    {
        var load = new TestServerLoad();
        server.Loader.OnLoad = (workspace, request, _) =>
        {
            load.Workspace = workspace;
            return Task.FromResult(new LoadResult(Samples.Orders(1500) with { Name = request.Table }, truncated, 321));
        };
        return load;
    }

    [Fact]
    public async Task Arguments_become_a_LoadRequest_on_the_sessions_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        var load = Start(server);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync(
            "workspace_load",
            Args(("profile", "local"), ("sql", "select * from orders where total > ?"), ("table", "orders"), ("params", JsonDocument.Parse("[10, \"x\", null]").RootElement)),
            cancellationToken: ct));

        Assert.Equal(
            """{"table":"orders","columns":[{"name":"id","type":"BIGINT"},{"name":"total","type":"DECIMAL(18,4)"}],"row_count":1500,"truncated":false,"elapsed_ms":321}""",
            json.GetRawText());

        var request = Assert.Single(server.Loader.Requests);
        Assert.Equal("local", request.Profile);
        Assert.Equal("select * from orders where total > ?", request.Sql);
        Assert.Equal<object?>([10L, "x", null], request.Parameters);
        Assert.Equal("orders", request.Table);
        Assert.False(request.Replace);
        Assert.Null(request.Limits);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.NotNull(load.Workspace);
        Assert.Equal(entry.SessionId, load.Workspace.SessionId);
        Assert.Same(server.Workspaces.For(entry.SessionId), load.Workspace);
    }

    [Fact]
    public async Task Replace_and_limits_are_passed_on()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server);
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync(
            "workspace_load",
            Args(("profile", "local"), ("sql", "select 1"), ("table", "t"), ("replace", true), ("max_rows", 5_000_000_000L), ("max_bytes", 2048), ("timeout_seconds", 600)),
            cancellationToken: ct));
        Success(await client.CallToolAsync(
            "workspace_load",
            Args(("profile", "local"), ("sql", "select 1"), ("table", "t"), ("max_bytes", 1024)),
            cancellationToken: ct));

        var requests = server.Loader.Requests;
        Assert.True(requests[0].Replace);
        Assert.Equal(new RequestedLoadLimits(5_000_000_000L, 2048, TimeSpan.FromMinutes(10)), requests[0].Limits);
        Assert.False(requests[1].Replace);
        Assert.Equal(new RequestedLoadLimits(MaxBytes: 1024), requests[1].Limits);
    }

    [Fact]
    public async Task Truncated_load_says_so()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server, truncated: true);
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1"), ("table", "t")), cancellationToken: ct));

        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Contains("max_rows", json.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1orders")]
    [InlineData("order-lines")]
    [InlineData("orders; drop table x")]
    [InlineData("\"orders\"")]
    [InlineData("tilaukset_ä")]
    [InlineData("main.orders")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234")]
    public async Task Invalid_table_name_is_USAGE_and_nothing_is_loaded(string table)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server);
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1"), ("table", table)), cancellationToken: ct), "USAGE");

        Assert.Contains("not a valid workspace table name", message, StringComparison.Ordinal);
        Assert.Empty(server.Loader.Requests);
        Assert.Equal(ErrorCode.Usage, Assert.Single(server.Activity.Entries).Error);
    }

    [Fact]
    public async Task Longest_valid_table_name_is_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server);
        var client = await server.ConnectAsync("x", ct);
        var table = "_" + new string('a', 62);

        Success(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1"), ("table", table)), cancellationToken: ct));

        Assert.Equal(table, Assert.Single(server.Loader.Requests).Table);
    }

    [Fact]
    public async Task Unknown_profile_is_UNKNOWN_PROFILE()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Loader.OnLoad = (_, request, _) =>
            throw new LocalMcpException(ErrorCode.UnknownProfile, $"There is no profile named '{request.Profile}'.");
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_load", Args(("profile", "nope"), ("sql", "select 1"), ("table", "t")), cancellationToken: ct), "UNKNOWN_PROFILE");

        Assert.Equal("There is no profile named 'nope'.", message);
        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("nope", entry.Profile);
        Assert.Equal(ErrorCode.UnknownProfile, entry.Error);
    }

    [Fact]
    public async Task Workspace_size_cap_is_LIMIT_EXCEEDED()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        server.Loader.OnLoad = (_, _, _) =>
            throw new LocalMcpException(ErrorCode.LimitExceeded, "The workspace reached its size limit of 10 GiB.");
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1"), ("table", "t")), cancellationToken: ct), "LIMIT_EXCEEDED");

        Assert.Contains("size limit", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("max_rows", 0)]
    [InlineData("max_bytes", -1)]
    [InlineData("timeout_seconds", 0)]
    public async Task Non_positive_limit_is_USAGE(string name, int value)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server);
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1"), ("table", "t"), (name, value)), cancellationToken: ct), "USAGE");

        Assert.Contains(name, message, StringComparison.Ordinal);
        Assert.Empty(server.Loader.Requests);
    }

    [Fact]
    public async Task Missing_or_wrongly_typed_arguments_are_USAGE_and_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server);
        var client = await server.ConnectAsync("x", ct);

        Assert.Equal("The argument 'table' is required.", Error(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1")), cancellationToken: ct), "USAGE"));
        Assert.Equal("The argument 'profile' is required.", Error(await client.CallToolAsync("workspace_load", Args(("profile", " "), ("sql", "select 1"), ("table", "t")), cancellationToken: ct), "USAGE"));
        Assert.Equal("The argument 'replace' must be a boolean, not a string.", Error(await client.CallToolAsync("workspace_load", Args(("profile", "local"), ("sql", "select 1"), ("table", "t"), ("replace", "yes")), cancellationToken: ct), "USAGE"));

        Assert.Empty(server.Loader.Requests);
        Assert.Equal(3, server.Activity.Entries.Count);
        Assert.All(server.Activity.Entries, e => Assert.Equal(ErrorCode.Usage, e.Error));
        Assert.All(server.Activity.Entries, e => Assert.Equal("workspace_load", e.Tool));
    }

    [Fact]
    public async Task Activity_entry_records_profile_sql_target_table_params_and_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync();
        Start(server);
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync(
            "workspace_load",
            Args(("profile", "local"), ("sql", "select * from orders where id > ?"), ("table", "orders"), ("params", JsonDocument.Parse("[5]").RootElement)),
            cancellationToken: ct));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("workspace_load", entry.Tool);
        Assert.Equal("local", entry.Profile);
        Assert.Equal("select * from orders where id > ?", entry.Statement);
        Assert.Equal("""{"table":"orders"}""", entry.ArgumentsJson);
        Assert.Equal("[5]", entry.ParametersJson);
        Assert.Equal(1500, entry.RowCount);
        Assert.Null(entry.Error);
    }

    private sealed class TestServerLoad
    {
        public IWorkspace? Workspace { get; set; }
    }
}
