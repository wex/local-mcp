using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceOpenToolTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private sealed record OpenCall(string SessionId, SavedWorkspaceLocation Source, bool Replace);

    private async Task<(TestServer Server, List<OpenCall> Calls)> StartAsync(FolderAccess access = FolderAccess.ReadOnly)
    {
        var server = await TestServer.StartAsync();
        await server.Folders.SaveAsync(new SharedFolder { Name = "inbox", Path = _folder.Path, Access = access }, TestContext.Current.CancellationToken);
        var calls = new List<OpenCall>();
        server.Workspaces.OnOpen = (session, source, replace, _) =>
        {
            lock (calls)
            {
                calls.Add(new OpenCall(session, source, replace));
            }

            return Task.FromResult(new WorkspaceOpenResult([Samples.Orders(7)], 11));
        };
        return (server, calls);
    }

    [Fact]
    public async Task Opens_by_name_and_returns_the_tables_with_columns()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        var json = Success(await client.CallToolAsync("workspace_open", Args(("name", "monthly")), cancellationToken: ct));

        Assert.Equal(
            """{"name":"monthly","tables":[{"name":"orders","columns":[{"name":"id","type":"BIGINT"},{"name":"total","type":"DECIMAL(18,4)"}],"row_count":7}],"elapsed_ms":11}""",
            json.GetRawText());
        var call = Assert.Single(calls);
        Assert.Equal("monthly", call.Source.Name);
        Assert.False(call.Replace);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("workspace_open", entry.Tool);
        Assert.Equal(entry.SessionId, call.SessionId);
        Assert.Equal("""{"name":"monthly"}""", entry.ArgumentsJson);
        Assert.Equal(7, entry.RowCount);
    }

    [Fact]
    public async Task Opens_a_file_from_a_read_only_folder_with_replace()
    {
        var ct = TestContext.Current.CancellationToken;
        var full = _folder.File(@"from-colleague\q3.duckdb", "not checked here");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_open", Args(("path", "inbox/from-colleague/q3.duckdb"), ("replace", true)), cancellationToken: ct));

        Assert.Equal("inbox/from-colleague/q3.duckdb", json.GetProperty("path").GetString());
        Assert.DoesNotContain(_folder.Path, json.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var call = Assert.Single(calls);
        Assert.Equal(Path.GetFullPath(full), call.Source.File!.FullPath);
        Assert.True(call.Replace);
        Assert.Equal("""{"path":"inbox/from-colleague/q3.duckdb","replace":true}""", Assert.Single(server.Activity.Entries).ArgumentsJson);
    }

    [Theory]
    [InlineData(null, null, "Pass either 'name'")]
    [InlineData("a", "inbox/a.duckdb", "Pass either 'name'")]
    [InlineData("../monthly", null, "looks like a file")]
    [InlineData("month ly", null, "not a valid saved workspace name")]
    [InlineData(null, "inbox/missing.duckdb", "does not exist")]
    [InlineData(null, "inbox/a.parquet", "must name a .duckdb file")]
    [InlineData(null, "inbox/../../a.duckdb", "leaves the shared folder")]
    [InlineData(null, @"\\server\share\a.duckdb", "no shared folder")]
    public async Task Bad_name_or_path_is_USAGE_and_nothing_is_opened(string? name, string? path, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.parquet");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var args = new Dictionary<string, object?>();
        if (name is not null)
        {
            args["name"] = name;
        }

        if (path is not null)
        {
            args["path"] = path;
        }

        var message = Error(await client.CallToolAsync("workspace_open", args, cancellationToken: ct), "USAGE");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Existing_tables_without_replace_is_the_managers_USAGE()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, _) = await StartAsync();
        await using var __ = server;
        server.Workspaces.OnOpen = (_, _, replace, _) => replace
            ? Task.FromResult(new WorkspaceOpenResult([Samples.Orders(1)], 1))
            : throw new LocalMcpException(ErrorCode.Usage, "The workspace already has table 'orders'. Pass replace true to replace them.");
        var client = await server.ConnectAsync("x", ct);

        Assert.Contains("replace", Error(await client.CallToolAsync("workspace_open", Args(("name", "monthly")), cancellationToken: ct), "USAGE"), StringComparison.Ordinal);
        Success(await client.CallToolAsync("workspace_open", Args(("name", "monthly"), ("replace", true)), cancellationToken: ct));
    }
}
