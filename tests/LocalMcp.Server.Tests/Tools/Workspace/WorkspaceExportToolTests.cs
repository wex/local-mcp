using System.Text.Json;
using LocalMcp.Core.Contracts;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

public sealed class WorkspaceExportToolTests : IDisposable
{
    private readonly TempFolder _writable = new();
    private readonly TempFolder _readOnly = new();

    public void Dispose()
    {
        _writable.Dispose();
        _readOnly.Dispose();
    }

    private sealed record ExportCall(string SessionId, string Sql, IReadOnlyList<object?> Parameters, ResolvedPath File, FileFormat Format, ExportOptions? Options);

    private async Task<(TestServer Server, List<ExportCall> Calls)> StartAsync()
    {
        var server = await TestServer.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await server.Folders.SaveAsync(new SharedFolder { Name = "out", Path = _writable.Path, Access = FolderAccess.ReadWrite }, ct);
        await server.Folders.SaveAsync(new SharedFolder { Name = "reports", Path = _readOnly.Path, Access = FolderAccess.ReadOnly }, ct);
        var calls = new List<ExportCall>();
        server.Workspaces.Configure = ws => ws.OnExport = (sql, parameters, file, format, _) =>
        {
            lock (calls)
            {
                calls.Add(new ExportCall(ws.SessionId, sql, parameters, file, format, ws.LastExportOptions));
            }

            // The workspace reports the absolute path; the tool must not pass it on.
            var result = new ExportResult(file.FullPath, format, 1234, 56789, 40);
            return Task.FromResult(format == FileFormat.Xlsx
                ? result with { Sheet = ws.LastExportOptions?.Sheet ?? "Sheet1", CellsCut = 2, CellsCleaned = 0 }
                : result);
        };
        return (server, calls);
    }

    [Fact]
    public async Task Resolves_the_path_for_writing_and_returns_the_agent_facing_path()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var result = await client.CallToolAsync(
            "workspace_export",
            Args(("sql", "select * from orders where total > ?"), ("path", "out/sales.csv"), ("params", JsonDocument.Parse("[100]").RootElement)),
            cancellationToken: ct);
        var json = Success(result);

        Assert.Equal("""{"path":"out/sales.csv","format":"csv","row_count":1234,"bytes":56789,"elapsed_ms":40}""", json.GetRawText());
        Assert.DoesNotContain(JsonSerializer.Serialize(_writable.Path).Trim('"'), JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);

        var call = Assert.Single(calls);
        Assert.Equal("select * from orders where total > ?", call.Sql);
        Assert.Equal<object?>([100L], call.Parameters);
        Assert.Equal(Path.Combine(_writable.Path, "sales.csv"), call.File.FullPath);
        Assert.Equal("out", call.File.Folder.Name);
        Assert.Equal(FileFormat.Csv, call.Format);
        Assert.Equal(Assert.Single(server.Activity.Entries).SessionId, call.SessionId);
    }

    [Theory]
    [InlineData(@"OUT\2026\.\sales.parquet", null, "out/2026/sales.parquet", FileFormat.Parquet)]
    [InlineData("out/x/../sales.pq", null, "out/sales.pq", FileFormat.Parquet)]
    [InlineData("out/sales.data", "csv", "out/sales.data", FileFormat.Csv)]
    [InlineData("out/sales.csv", "PARQUET", "out/sales.csv", FileFormat.Parquet)]
    [InlineData("out/sales.json", null, "out/sales.json", FileFormat.Json)]
    [InlineData("out/sales.ndjson", null, "out/sales.ndjson", FileFormat.Ndjson)]
    [InlineData("out/sales.JSONL", null, "out/sales.JSONL", FileFormat.Ndjson)]
    [InlineData("out/sales.txt", "Json", "out/sales.txt", FileFormat.Json)]
    [InlineData("out/sales.txt", "ndjson", "out/sales.txt", FileFormat.Ndjson)]
    [InlineData("out/sales.xlsx", null, "out/sales.xlsx", FileFormat.Xlsx)]
    [InlineData("out/sales.XLSX", null, "out/sales.XLSX", FileFormat.Xlsx)]
    [InlineData("out/sales.txt", "xlsx", "out/sales.txt", FileFormat.Xlsx)]
    [InlineData("out/sales.xlsx", "csv", "out/sales.xlsx", FileFormat.Csv)]
    public async Task Path_is_normalised_and_format_comes_from_the_argument_or_the_extension(string path, string? format, string expectedPath, FileFormat expectedFormat)
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var args = Args(("sql", "select 1"), ("path", path));
        if (format is not null)
        {
            args["format"] = format;
        }

        var json = Success(await client.CallToolAsync("workspace_export", args, cancellationToken: ct));

        Assert.Equal(expectedPath, json.GetProperty("path").GetString());
        Assert.Equal(expectedFormat, Assert.Single(calls).Format);
        Assert.Equal(expectedFormat.ToString().ToLowerInvariant(), json.GetProperty("format").GetString());
    }

    [Fact]
    public async Task Sheet_is_passed_on_and_the_Excel_fields_are_reported()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var json = Success(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/sales.xlsx"), ("sheet", "Sales 2026")), cancellationToken: ct));

        Assert.Equal("""{"path":"out/sales.xlsx","format":"xlsx","row_count":1234,"bytes":56789,"elapsed_ms":40,"sheet":"Sales 2026","cells_cut":2,"cells_cleaned":0}""", json.GetRawText());
        Assert.Equal("Sales 2026", Assert.Single(calls).Options?.Sheet);
        Assert.Equal("""{"path":"out/sales.xlsx","sheet":"Sales 2026"}""", Assert.Single(server.Activity.Entries).ArgumentsJson);

        Success(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/plain.xlsx")), cancellationToken: ct));
        Assert.Null(calls[1].Options?.Sheet);
    }

    [Theory]
    [InlineData("out/sales.csv", null)]
    [InlineData("out/sales.xlsx", "parquet")]
    public async Task Sheet_for_another_format_is_USAGE_and_nothing_is_exported(string path, string? format)
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var args = Args(("sql", "select 1"), ("path", path), ("sheet", "Data"));
        if (format is not null)
        {
            args["format"] = format;
        }

        var message = Error(await client.CallToolAsync("workspace_export", args, cancellationToken: ct), "USAGE");

        Assert.Contains("'sheet' applies only to Excel", message, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Existing_file_fails_without_overwrite_and_is_replaced_with_it()
    {
        var ct = TestContext.Current.CancellationToken;
        _writable.File("sales.csv");
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var message = Error(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/sales.csv")), cancellationToken: ct), "USAGE");
        Assert.Contains("overwrite", message, StringComparison.Ordinal);
        Assert.Empty(calls);

        Success(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/sales.csv"), ("overwrite", true)), cancellationToken: ct));
        Assert.Single(calls);
    }

    [Theory]
    [InlineData("reports/sales.csv", null, "read-only")]
    [InlineData("nowhere/sales.csv", null, "no shared folder named 'nowhere'")]
    [InlineData("out/../escape.csv", null, "leaves the shared folder")]
    [InlineData(@"C:\temp\sales.csv", null, "no shared folder")]
    [InlineData("out/sales", null, "cannot be told from the file name")]
    [InlineData("out/sales.csv", "xml", "'csv', 'parquet', 'xlsx', 'json' or 'ndjson'")]
    [InlineData("out/sales.xls", "csv", ".xls files cannot be written")]
    [InlineData("out/sales.xlsm", null, ".xlsm files cannot be written")]
    [InlineData("out/sales.XLSB", "xlsx", ".xlsb files cannot be written")]
    [InlineData("out/sales.xltm", "xlsx", ".xltm files cannot be written")]
    public async Task Bad_path_folder_or_format_is_USAGE_and_nothing_is_written(string path, string? format, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        var args = Args(("sql", "select 1"), ("path", path));
        if (format is not null)
        {
            args["format"] = format;
        }

        var message = Error(await client.CallToolAsync("workspace_export", args, cancellationToken: ct), "USAGE");

        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.Empty(calls);
        Assert.Equal(ErrorCode.Usage, Assert.Single(server.Activity.Entries).Error);
    }

    [Fact]
    public async Task Export_limit_is_LIMIT_EXCEEDED()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, _) = await StartAsync();
        await using var __ = server;
        server.Workspaces.Configure = ws => ws.OnExport = (_, _, _, _, _) =>
            throw new LocalMcpException(ErrorCode.LimitExceeded, "The export reached the size limit.");
        var client = await server.ConnectAsync("x", ct);

        Error(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/a.csv")), cancellationToken: ct), "LIMIT_EXCEEDED");
    }

    [Fact]
    public async Task Missing_arguments_are_USAGE()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, calls) = await StartAsync();
        await using var _ = server;
        var client = await server.ConnectAsync("x", ct);

        Assert.Equal("The argument 'path' is required.", Error(await client.CallToolAsync("workspace_export", Args(("sql", "select 1")), cancellationToken: ct), "USAGE"));
        Assert.Equal("The argument 'sql' is required.", Error(await client.CallToolAsync("workspace_export", Args(("sql", " "), ("path", "out/a.csv")), cancellationToken: ct), "USAGE"));
        Assert.Equal("The argument 'overwrite' must be a boolean, not a string.", Error(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/a.csv"), ("overwrite", "true")), cancellationToken: ct), "USAGE"));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Activity_entry_records_sql_target_file_params_and_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, _) = await StartAsync();
        await using var __ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        Success(await client.CallToolAsync(
            "workspace_export",
            Args(("sql", "select * from orders where id > ?"), ("path", "out/orders.parquet"), ("params", JsonDocument.Parse("[1]").RootElement)),
            cancellationToken: ct));

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("workspace_export", entry.Tool);
        Assert.Null(entry.Profile);
        Assert.Equal("select * from orders where id > ?", entry.Statement);
        Assert.Equal("""{"path":"out/orders.parquet"}""", entry.ArgumentsJson);
        Assert.Equal("[1]", entry.ParametersJson);
        Assert.Equal(1234, entry.RowCount);
    }

    [Fact]
    public async Task A_call_whose_arguments_cannot_be_bound_still_logs_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, _) = await StartAsync();
        await using var __ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        Error(await client.CallToolAsync("workspace_export", Args(("sql", "select 1"), ("path", "out/a.csv"), ("overwrite", "true")), cancellationToken: ct), "USAGE");

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal(ErrorCode.Usage, entry.Error);
        Assert.Equal("select 1", entry.Statement);
        Assert.Equal("""{"path":"out/a.csv","overwrite":"true"}""", entry.ArgumentsJson);
    }

    [Fact]
    public async Task Activity_entry_records_format_and_overwrite_when_given()
    {
        var ct = TestContext.Current.CancellationToken;
        var (server, _) = await StartAsync();
        await using var __ = server;
        var client = await server.ConnectAsync("claude-code", ct);

        await client.CallToolAsync(
            "workspace_export",
            Args(("sql", "select 1"), ("path", "out/data.txt"), ("format", "csv"), ("overwrite", true)),
            cancellationToken: ct);

        var entry = Assert.Single(server.Activity.Entries);
        Assert.Equal("select 1", entry.Statement);
        Assert.Equal("""{"path":"out/data.txt","format":"csv","overwrite":true}""", entry.ArgumentsJson);
    }
}
