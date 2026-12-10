using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceSaveToolTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private sealed record SaveCall(string SessionId, SavedWorkspaceLocation Target, bool Overwrite);

    private async Task<(TestServer Server, List<SaveCall> Calls)> StartAsync(FolderAccess access = FolderAccess.ReadWrite)
    {
        var server = await TestServer.StartAsync();
        await server.Folders.SaveAsync(new SharedFolder { Name = "out", Path = _folder.Path, Access = access }, TestContext.Current.CancellationToken);
        var calls = new List<SaveCall>();
        server.Workspaces.OnSave = (session, target, overwrite, _) =>
        {
            lock (calls)
            {
                calls.Add(new SaveCall(session, target, overwrite));
            }

            return Task.FromResult(new WorkspaceSaveResult([Samples.Orders(2), Samples.Orders(3) with { Name = "stats.daily" }], 12288, 9));
        };
        return (server, calls);
    }

    [Fact]
    public async Task Saves_by_name_and_returns_the_tables()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        var json = Success(await client.CallToolAsync("workspace_save", Args(("name", "Monthly_2026")), cancellationToken: ct));

        Assert.Equal(
            """{"name":"Monthly_2026","tables":[{"table":"orders","row_count":2},{"table":"stats.daily","row_count":3}],"bytes":12288,"elapsed_ms":9}""",
            json.GetRawText());
        var call = Assert.Single(calls);
        Assert.Equal("Monthly_2026", call.Target.Name);
        Assert.Null(call.Target.File);
        Assert.False(call.Overwrite);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("workspace_save", entry.Tool);
        Assert.Equal(entry.SessionId, call.SessionId);
        Assert.Null(entry.Statement);
        Assert.Null(entry.Profile);
        Assert.Equal("""{"name":"Monthly_2026"}""", entry.ArgumentsJson);
        Assert.Equal(5, entry.RowCount);
    }

    [Fact]
    public async Task Overwrite_is_passed_on_and_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        Success(await client.CallToolAsync("workspace_save", Args(("name", "monthly"), ("overwrite", true)), cancellationToken: ct));

        Assert.True(Assert.Single(calls).Overwrite);
        Assert.Equal("""{"name":"monthly","overwrite":true}""", Assert.Single(server.Activity.Entries).ArgumentsJson);
    }

    [Fact]
    public async Task Saves_to_a_shared_folder_file_resolved_for_writing()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_folder.Path, "2026"));
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_save", Args(("path", @"out\2026\.\keep.DuckDB")), cancellationToken: ct));

        Assert.Equal("out/2026/keep.DuckDB", json.GetProperty("path").GetString());
        Assert.False(json.TryGetProperty("name", out var noName), noName.ToString());
        Assert.DoesNotContain(_folder.Path, json.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var file = Assert.Single(calls).Target.File;
        Assert.NotNull(file);
        Assert.Equal(Path.Combine(_folder.Path, "2026", "keep.DuckDB"), file.FullPath);
        Assert.Equal("out", file.Folder.Name);
        Assert.False(file.Overwrite);
        Assert.Equal("""{"path":"out\\2026\\.\\keep.DuckDB"}""", Assert.Single(server.Activity.Entries).ArgumentsJson);
    }

    [Fact]
    public async Task An_existing_file_needs_overwrite()
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("keep.duckdb", "old");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_save", Args(("path", "out/keep.duckdb")), cancellationToken: ct), "USAGE");
        Assert.Contains("overwrite", message, StringComparison.Ordinal);
        Assert.Empty(calls);

        Success(await client.CallToolAsync("workspace_save", Args(("path", "out/keep.duckdb"), ("overwrite", true)), cancellationToken: ct));
        Assert.True(Assert.Single(calls).Target.File!.Overwrite);
    }

    [Theory]
    [InlineData(null, null, "Pass either 'name'")]
    [InlineData("monthly", "out/a.duckdb", "Pass either 'name'")]
    [InlineData("bad name", null, "not a valid saved workspace name")]
    [InlineData("-dash", null, "not a valid saved workspace name")]
    [InlineData("trailing.", null, "not a valid saved workspace name")]
    [InlineData("CON", null, "not a valid saved workspace name")]
    [InlineData("nul.backup", null, "not a valid saved workspace name")]
    [InlineData("ÄÖ", null, "not a valid saved workspace name")]
    [InlineData("monthly.duckdb", null, "looks like a file")]
    [InlineData("out/monthly", null, "looks like a file")]
    [InlineData(null, "out/a.csv", "must name a .duckdb file")]
    [InlineData(null, "out/../escape.duckdb", "leaves the shared folder")]
    [InlineData(null, @"C:\temp\a.duckdb", "no shared folder")]
    [InlineData(null, "nowhere/a.duckdb", "no shared folder named 'nowhere'")]
    public async Task Bad_name_or_path_is_USAGE_and_nothing_is_saved(string? name, string? path, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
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

        var message = Error(await client.CallToolAsync("workspace_save", args, cancellationToken: ct), "USAGE");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Empty(calls);
        Assert.Equal(ErrorCode.Usage, Assert.Single(server.Activity.Entries).Error);
    }

    [Fact]
    public async Task A_read_only_folder_cannot_be_saved_to()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync(FolderAccess.ReadOnly);
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_save", Args(("path", "out/a.duckdb")), cancellationToken: ct), "USAGE");

        Assert.Contains("read-only", message, StringComparison.Ordinal);
        Assert.Empty(calls);
    }
}
