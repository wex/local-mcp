using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceImportToolTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private sealed record ImportCall(string SessionId, string Table, ResolvedPath File, FileFormat Format, bool Replace);

    private async Task<(TestServer Server, List<ImportCall> Calls)> StartAsync(FolderAccess access = FolderAccess.ReadOnly)
    {
        var server = await TestServer.StartAsync();
        await server.Folders.SaveAsync(new SharedFolder { Name = "inbox", Path = _folder.Path, Access = access }, TestContext.Current.CancellationToken);
        var calls = new List<ImportCall>();
        server.Workspaces.Configure = ws => ws.OnImport = (table, file, format, replace, _) =>
        {
            lock (calls)
            {
                calls.Add(new ImportCall(ws.SessionId, table, file, format, replace));
            }

            return Task.FromResult(Samples.Orders(42) with { Name = table });
        };
        return (server, calls);
    }

    [Fact]
    public async Task Resolves_the_path_for_reading_and_imports_into_the_sessions_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        var full = _folder.File(@"2026\sales.csv");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_import", Args(("path", "inbox/2026/sales.csv"), ("table", "sales")), cancellationToken: ct));

        Assert.Equal(
            """{"table":"sales","columns":[{"name":"id","type":"BIGINT"},{"name":"total","type":"DECIMAL(18,4)"}],"row_count":42}""",
            json.GetRawText());
        var call = Assert.Single(calls);
        Assert.Equal("sales", call.Table);
        Assert.Equal(Path.GetFullPath(full), call.File.FullPath);
        Assert.Equal("inbox", call.File.Folder.Name);
        Assert.Equal(FileFormat.Csv, call.Format);
        Assert.False(call.Replace);
        Assert.Equal(Assert.Single(server.Activity.Entries).SessionId, call.SessionId);
        Assert.DoesNotContain(_folder.Path, json.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("inbox/a.parquet", null, FileFormat.Parquet)]
    [InlineData("inbox/a.PQ", null, FileFormat.Parquet)]
    [InlineData("inbox/a.CSV", null, FileFormat.Csv)]
    [InlineData("inbox/a.txt", "csv", FileFormat.Csv)]
    [InlineData("inbox/a.csv", "Parquet", FileFormat.Parquet)]
    [InlineData("inbox/a.xlsx", null, FileFormat.Xlsx)]
    [InlineData("inbox/a.json", null, FileFormat.Json)]
    [InlineData("inbox/a.ndjson", null, FileFormat.Ndjson)]
    [InlineData("inbox/a.JSONL", null, FileFormat.Ndjson)]
    [InlineData("inbox/a.txt", "XLSX", FileFormat.Xlsx)]
    [InlineData("inbox/a.txt", "json", FileFormat.Json)]
    [InlineData("inbox/a.txt", "ndjson", FileFormat.Ndjson)]
    public async Task Format_comes_from_the_argument_or_the_extension(string path, string? format, FileFormat expected)
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File(path["inbox/".Length..]);
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var args = Args(("path", path), ("table", "t"), ("replace", true));
        if (format is not null)
        {
            args["format"] = format;
        }

        Success(await client.CallToolAsync("workspace_import", args, cancellationToken: ct));

        var call = Assert.Single(calls);
        Assert.Equal(expected, call.Format);
        Assert.True(call.Replace);
    }

    [Theory]
    [InlineData("inbox/a.txt", null, "cannot be told from the file name")]
    [InlineData("inbox/a.csv", "xml", "'csv', 'parquet', 'xlsx', 'json' or 'ndjson'")]
    [InlineData("inbox/a.xlsm", null, ".xlsm files cannot be imported")]
    [InlineData("inbox/a.xls", "xlsx", ".xls files cannot be imported")]
    [InlineData("inbox/a.xlsb", null, ".xlsb files cannot be imported")]
    [InlineData("nowhere/a.csv", null, "no shared folder named 'nowhere'")]
    [InlineData("inbox/missing.csv", null, "does not exist")]
    [InlineData("inbox/../outside.csv", null, "leaves the shared folder")]
    [InlineData(@"C:\data\a.csv", null, "no shared folder")]
    public async Task Bad_path_or_format_is_USAGE_and_no_workspace_is_touched(string path, string? format, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.txt");
        _folder.File("a.csv");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var created = 0;
        var configure = server.Workspaces.Configure;
        server.Workspaces.Configure = ws =>
        {
            Interlocked.Increment(ref created);
            configure?.Invoke(ws);
        };
        var client = await server.ConnectAsync("x", ct);

        var args = Args(("path", path), ("table", "t"));
        if (format is not null)
        {
            args["format"] = format;
        }

        var message = Error(await client.CallToolAsync("workspace_import", args, cancellationToken: ct), "USAGE");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Empty(calls);
        Assert.Equal(0, created);
        Assert.Equal(ErrorCode.Usage, Assert.Single(server.Activity.Entries).Error);
    }

    [Theory]
    [InlineData("2026-sales")]
    [InlineData("9lives")]
    [InlineData("a b")]
    public async Task Invalid_table_name_is_USAGE(string table)
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.csv");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_import", Args(("path", "inbox/a.csv"), ("table", table)), cancellationToken: ct), "USAGE");

        Assert.Contains("not a valid workspace table name", message, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Existing_table_without_replace_is_the_workspaces_USAGE()
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.csv");
        var (server, _) = await StartAsync();
        await using var __ = server;
        server.Workspaces.Configure = ws => ws.OnImport = (table, _, _, replace, _) =>
            replace ? Task.FromResult(Samples.Orders(1)) : throw new LocalMcpException(ErrorCode.Usage, $"The workspace already has a table named '{table}'; pass replace to replace it.");
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_import", Args(("path", "inbox/a.csv"), ("table", "orders")), cancellationToken: ct), "USAGE");
        Assert.Contains("replace", message, StringComparison.Ordinal);

        Success(await client.CallToolAsync("workspace_import", Args(("path", "inbox/a.csv"), ("table", "orders"), ("replace", true)), cancellationToken: ct));
    }

    [Fact]
    public async Task Activity_entry_records_the_path_table_and_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.csv");
        var (server, _) = await StartAsync();
        await using var __ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync("workspace_import", Args(("path", "inbox/a.csv"), ("table", "orders")), cancellationToken: ct));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("workspace_import", entry.Tool);
        Assert.Null(entry.Profile);
        Assert.Null(entry.Statement);
        Assert.Equal("""{"path":"inbox/a.csv","table":"orders"}""", entry.ArgumentsJson);
        Assert.Null(entry.ParametersJson);
        Assert.Equal(42, entry.RowCount);
    }

    [Fact]
    public async Task Activity_entry_records_format_and_replace_when_given()
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.txt");
        var (server, _) = await StartAsync();
        await using var __ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        await client.CallToolAsync("workspace_import", Args(("path", "inbox/a.txt"), ("table", "orders"), ("format", "csv"), ("replace", true)), cancellationToken: ct);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Null(entry.Statement);
        Assert.Equal("""{"path":"inbox/a.txt","table":"orders","format":"csv","replace":true}""", entry.ArgumentsJson);
    }

    [Theory]
    [InlineData("inbox/a.csv", null)]
    [InlineData("inbox/a.txt", "json")]
    public async Task Sheet_for_a_file_that_is_not_Excel_is_USAGE_and_no_workspace_is_touched(string path, string? format)
    {
        var ct = TestContext.Current.CancellationToken;
        _folder.File("a.csv");
        _folder.File("a.txt");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var args = Args(("path", path), ("table", "t"), ("sheet", "Sheet1"));
        if (format is not null)
        {
            args["format"] = format;
        }

        var message = Error(await client.CallToolAsync("workspace_import", args, cancellationToken: ct), "USAGE");

        Assert.Contains("'sheet' applies only to Excel", message, StringComparison.Ordinal);
        Assert.Empty(calls);
        Assert.Contains("\"sheet\":\"Sheet1\"", Assert.Single(server.Activity.Entries).ArgumentsJson, StringComparison.Ordinal);
    }
}
