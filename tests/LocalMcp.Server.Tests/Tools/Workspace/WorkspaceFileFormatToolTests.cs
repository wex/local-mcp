using System.Globalization;
using System.Text.Json;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static LocalMcp.Server.Tests.ToolResultAssert;

namespace LocalMcp.Server.Tests.Tools.Workspace;

/// <summary>
/// workspace_import and workspace_export with Excel, JSON and NDJSON (WP 8D) through the real
/// tools and the real workspace (DuckDB), with a shared folder <c>data</c>.
/// </summary>
public sealed class WorkspaceFileFormatToolTests : IAsyncLifetime
{
    private readonly TempFolder _folder = new();
    private readonly AppPaths _paths = AppPaths.ForTemp();
    private TestServer? _server;
    private McpClient? _client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private McpClient Client => _client!;

    public async ValueTask InitializeAsync()
    {
        var folders = new InMemorySharedFolders(new SharedFolder { Name = "data", Path = _folder.Path, Access = FolderAccess.ReadWrite });
        _server = await TestServer.StartAsync(configure: services =>
        {
            services.AddSingleton(_paths);
            services.AddSingleton<ISharedFolders>(folders);
            services.AddServiceModules(typeof(CoreText).Assembly);
        });
        _client = await _server.ConnectAsync("x", Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        _folder.Dispose();
        try
        {
            Directory.Delete(Path.GetDirectoryName(_paths.DataDirectory)!, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<JsonElement> ImportAsync(params (string Name, object? Value)[] args) =>
        Success(await Client.CallToolAsync("workspace_import", Args(args), cancellationToken: Ct));

    private async Task<string> ImportFailsAsync(string code, params (string Name, object? Value)[] args) =>
        Error(await Client.CallToolAsync("workspace_import", Args(args), cancellationToken: Ct), code);

    private async Task<JsonElement> QueryAsync(string sql) =>
        Success(await Client.CallToolAsync("workspace_query", Args(("sql", sql)), cancellationToken: Ct));

    private static string Columns(JsonElement result) =>
        string.Join(", ", result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString() + " " + c.GetProperty("type").GetString()));

    [Fact]
    public async Task Json_array_with_nested_objects_and_lists()
    {
        _folder.File("orders.json", """[{"id": 1, "customer": {"city": "Oulu"}, "tags": ["a", "b"]}, {"id": 2, "customer": {"city": "Turku"}, "tags": []}]""");

        var result = await ImportAsync(("path", "data/orders.json"), ("table", "orders"));

        Assert.Equal("orders", result.GetProperty("table").GetString());
        Assert.Equal(2, result.GetProperty("row_count").GetInt64());
        Assert.Equal("id BIGINT, customer STRUCT(CITY VARCHAR), tags VARCHAR[]", Columns(result));
        var rows = (await QueryAsync("SELECT customer.city AS city, len(tags) AS n FROM orders ORDER BY id")).GetProperty("rows");
        Assert.Equal("Turku", rows[1].GetProperty("city").GetString());
        Assert.Equal(2, rows[0].GetProperty("n").GetInt64());
    }

    [Fact]
    public async Task Json_single_object_and_ndjson_by_extension_or_format()
    {
        _folder.File("one.json", """{"a": 1, "b": "x"}""");
        _folder.File("events.jsonl", "{\"id\":1}\n{\"id\":2}\n{\"id\":3}\n");
        _folder.File("events.txt", "{\"id\":1}\n{\"id\":2}\n");

        Assert.Equal(1, (await ImportAsync(("path", "data/one.json"), ("table", "one"))).GetProperty("row_count").GetInt64());
        Assert.Equal(3, (await ImportAsync(("path", "data/events.jsonl"), ("table", "events"))).GetProperty("row_count").GetInt64());
        Assert.Equal(2, (await ImportAsync(("path", "data/events.txt"), ("table", "txt"), ("format", "ndjson"))).GetProperty("row_count").GetInt64());
    }

    [Fact]
    public async Task Excel_with_header_types_and_a_named_sheet()
    {
        WriteWorkbook(Path.Combine(_folder.Path, "book.xlsx"));

        var first = await ImportAsync(("path", "data/book.xlsx"), ("table", "first"));
        Assert.Equal("id BIGINT, name VARCHAR, amount DOUBLE, paid BOOLEAN, day TIMESTAMP", Columns(first));
        Assert.Equal(2, first.GetProperty("row_count").GetInt64());

        var second = await ImportAsync(("path", "data/book.xlsx"), ("table", "second"), ("sheet", "SECOND"));
        Assert.Equal("total BIGINT", Columns(second));
        Assert.Equal(42, (await QueryAsync("SELECT total FROM second")).GetProperty("rows")[0].GetProperty("total").GetInt64());

        var day = (await QueryAsync("SELECT strftime(day, '%Y-%m-%d') AS d, name FROM first ORDER BY id")).GetProperty("rows");
        Assert.Equal("2026-12-10", day[0].GetProperty("d").GetString());
        Assert.Equal("inline", day[1].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Excel_by_format_argument_and_its_refusals()
    {
        WriteWorkbook(Path.Combine(_folder.Path, "book.bin"));
        _folder.File("macro.xlsm", "PK");
        _folder.File("old.xls", "x");
        _folder.File("fake.xlsx", "id,name\n1,x\n");

        Assert.Equal(2, (await ImportAsync(("path", "data/book.bin"), ("table", "t"), ("format", "xlsx"))).GetProperty("row_count").GetInt64());

        var missing = await ImportFailsAsync("USAGE", ("path", "data/book.bin"), ("table", "t2"), ("format", "xlsx"), ("sheet", "Third"));
        Assert.Equal("The workbook has no sheet named 'Third'. Its sheets: 'First', 'Second'.", missing);
        Assert.Contains(".xlsm files cannot be imported", await ImportFailsAsync("USAGE", ("path", "data/macro.xlsm"), ("table", "t3")), StringComparison.Ordinal);
        Assert.Contains(".xls files cannot be imported", await ImportFailsAsync("USAGE", ("path", "data/old.xls"), ("table", "t3"), ("format", "xlsx")), StringComparison.Ordinal);
        Assert.Contains("not an Excel .xlsx workbook", await ImportFailsAsync("USAGE", ("path", "data/fake.xlsx"), ("table", "t3")), StringComparison.Ordinal);

        var tables = Success(await Client.CallToolAsync("workspace_tables", Args(), cancellationToken: Ct));
        Assert.Single(tables.GetProperty("tables").EnumerateArray());
    }

    [Fact]
    public async Task Too_deep_json_is_USAGE_and_agent_sql_still_cannot_read_the_file()
    {
        _folder.File("deep.json", "[" + string.Concat(Enumerable.Repeat("[", 80)) + new string(']', 80) + "]");
        _folder.File("ok.json", """[{"a": 1}]""");

        Assert.Contains("deeper than an import accepts", await ImportFailsAsync("USAGE", ("path", "data/deep.json"), ("table", "deep")), StringComparison.Ordinal);
        await ImportAsync(("path", "data/ok.json"), ("table", "ok"));

        var literal = Path.Combine(_folder.Path, "ok.json").Replace("'", "''", StringComparison.Ordinal);
        Error(await Client.CallToolAsync("workspace_query", Args(("sql", $"SELECT * FROM read_json('{literal}')")), cancellationToken: Ct), "QUERY_ERROR");
    }

    [Theory]
    [InlineData("out.json", null, "json")]
    [InlineData("out.ndjson", null, "ndjson")]
    [InlineData("out.txt", "ndjson", "ndjson")]
    public async Task Json_and_ndjson_export_round_trip(string file, string? format, string expectedFormat)
    {
        _folder.File("orders.json", """[{"id": 1, "city": "Oulu", "tags": ["a"]}, {"id": 2, "city": "Turku", "tags": ["b", "c"]}]""");
        await ImportAsync(("path", "data/orders.json"), ("table", "orders"));

        var args = Args(("sql", "SELECT * FROM orders WHERE id >= ? ORDER BY id"), ("path", "data/" + file), ("params", new object[] { 1 }));
        if (format is not null)
        {
            args["format"] = format;
        }

        var export = Success(await Client.CallToolAsync("workspace_export", args, cancellationToken: Ct));
        Assert.Equal("data/" + file, export.GetProperty("path").GetString());
        Assert.Equal(expectedFormat, export.GetProperty("format").GetString());
        Assert.Equal(2, export.GetProperty("row_count").GetInt64());

        var back = await ImportAsync(("path", "data/" + file), ("table", "back"), ("format", expectedFormat));
        Assert.Equal("id BIGINT, city VARCHAR, tags VARCHAR[]", Columns(back));
        var diff = await QueryAsync("SELECT count(*) AS n FROM (SELECT * FROM orders EXCEPT SELECT * FROM back)");
        Assert.Equal(0, diff.GetProperty("rows")[0].GetProperty("n").GetInt64());
    }

    [Fact]
    public async Task Excel_export_writes_a_workbook_the_import_reads_back()
    {
        await QueryAsync("CREATE TABLE orders AS SELECT * FROM (VALUES (1, '=1+1', 2.5, DATE '2026-12-14', true), (2, NULL, NULL, NULL, false)) t(id, note, amount, day, paid)");

        var export = Success(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT * FROM orders ORDER BY id"), ("path", "data/orders.xlsx")), cancellationToken: Ct));

        Assert.Equal("data/orders.xlsx", export.GetProperty("path").GetString());
        Assert.Equal("xlsx", export.GetProperty("format").GetString());
        Assert.Equal(2, export.GetProperty("row_count").GetInt64());
        Assert.Equal(new FileInfo(Path.Combine(_folder.Path, "orders.xlsx")).Length, export.GetProperty("bytes").GetInt64());
        Assert.Equal("Sheet1", export.GetProperty("sheet").GetString());
        Assert.Equal(0, export.GetProperty("cells_cut").GetInt64());
        Assert.Equal(0, export.GetProperty("cells_cleaned").GetInt64());

        var back = await ImportAsync(("path", "data/orders.xlsx"), ("table", "back"), ("sheet", "Sheet1"));
        Assert.Equal("id BIGINT, note VARCHAR, amount DOUBLE, day TIMESTAMP, paid BOOLEAN", Columns(back));
        var rows = (await QueryAsync("SELECT note, amount, paid FROM back ORDER BY id")).GetProperty("rows");
        Assert.Equal("=1+1", rows[0].GetProperty("note").GetString());
        Assert.Equal(2.5, rows[0].GetProperty("amount").GetDouble());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("note").ValueKind);
        Assert.False(rows[1].GetProperty("paid").GetBoolean());

        var exists = Error(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT 1 AS x"), ("path", "data/orders.xlsx")), cancellationToken: Ct), "USAGE");
        Assert.Contains("overwrite", exists, StringComparison.Ordinal);
        Success(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT 1 AS x"), ("path", "data/orders.xlsx"), ("overwrite", true)), cancellationToken: Ct));
        Assert.Equal("x BIGINT", Columns(await ImportAsync(("path", "data/orders.xlsx"), ("table", "again"))));
    }

    [Fact]
    public async Task Excel_export_names_the_sheet_and_reports_changed_cells()
    {
        var export = Success(await Client.CallToolAsync(
            "workspace_export",
            Args(("sql", "SELECT 'a' || chr(1) || 'b' AS note, repeat('x', 40000) AS long"), ("path", "data/named.xlsx"), ("sheet", "Orders 2026")),
            cancellationToken: Ct));

        Assert.Equal("Orders 2026", export.GetProperty("sheet").GetString());
        Assert.Equal(1, export.GetProperty("cells_cut").GetInt64());
        Assert.Equal(1, export.GetProperty("cells_cleaned").GetInt64());
        Assert.Equal(1, (await ImportAsync(("path", "data/named.xlsx"), ("table", "named"), ("sheet", "orders 2026"))).GetProperty("row_count").GetInt64());
        var row = (await QueryAsync("SELECT note, length(long) AS n FROM named")).GetProperty("rows")[0];
        Assert.Equal("ab", row.GetProperty("note").GetString());
        Assert.Equal(32767, row.GetProperty("n").GetInt64());

        var message = Error(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT 1 AS x"), ("path", "data/bad.xlsx"), ("sheet", "History")), cancellationToken: Ct), "USAGE");
        Assert.Contains("cannot be an Excel sheet name", message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_folder.Path, "bad.xlsx")));

        var csv = Success(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT 1 AS x"), ("path", "data/plain.csv")), cancellationToken: Ct));
        Assert.False(csv.TryGetProperty("sheet", out _));
        Assert.False(csv.TryGetProperty("cells_cut", out _));
        Assert.False(csv.TryGetProperty("cells_cleaned", out _));
    }

    [Fact]
    public async Task Excel_export_over_the_sheet_limits_is_LIMIT_EXCEEDED_and_writes_nothing()
    {
        var message = Error(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT * FROM range(1048576)"), ("path", "data/huge.xlsx")), cancellationToken: Ct), "LIMIT_EXCEEDED");

        Assert.Contains("1,048,575", message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder.Path));
        Assert.Contains(".xlsm files cannot be written", Error(await Client.CallToolAsync("workspace_export", Args(("sql", "SELECT 1 AS x"), ("path", "data/macro.xlsm"), ("format", "xlsx")), cancellationToken: Ct), "USAGE"), StringComparison.Ordinal);
    }

    /// <summary>Sheets 'First' (a header and two rows of each type) and 'Second' (one number).</summary>
    private static void WriteWorkbook(string path)
    {
        using var document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var workbook = document.AddWorkbookPart();
        workbook.Workbook = new Workbook();
        var styles = workbook.AddNewPart<WorkbookStylesPart>();
        styles.Stylesheet = new Stylesheet(
            new Fonts(new Font()),
            new Fills(new Fill(new PatternFill { PatternType = PatternValues.None })),
            new Borders(new Border()),
            new CellFormats(new CellFormat { NumberFormatId = 0 }, new CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }));
        var strings = workbook.AddNewPart<SharedStringTablePart>();
        string[] shared = ["id", "name", "amount", "paid", "day", "Alice"];
        strings.SharedStringTable = new SharedStringTable(shared.Select(s => new SharedStringItem(new Text(s))));

        static Cell S(string r, int index) => new() { CellReference = r, DataType = CellValues.SharedString, CellValue = new CellValue(index.ToString(CultureInfo.InvariantCulture)) };
        static Cell N(string r, string value, uint style = 0) => new() { CellReference = r, CellValue = new CellValue(value), StyleIndex = style == 0 ? null : (UInt32Value)style };
        static Cell B(string r, bool value) => new() { CellReference = r, DataType = CellValues.Boolean, CellValue = new CellValue(value ? "1" : "0") };

        var first = workbook.AddNewPart<WorksheetPart>();
        first.Worksheet = new Worksheet(new SheetData(
            new Row(S("A1", 0), S("B1", 1), S("C1", 2), S("D1", 3), S("E1", 4)) { RowIndex = 1 },
            new Row(N("A2", "1"), S("B2", 5), N("C2", "1.5"), B("D2", true), N("E2", "46366", 1)) { RowIndex = 2 },
            new Row(
                N("A3", "2"),
                new Cell { CellReference = "B3", DataType = CellValues.InlineString, InlineString = new InlineString(new Text("inline")) },
                new Cell { CellReference = "C3", CellFormula = new CellFormula("C2*2"), CellValue = new CellValue("3") },
                B("D3", false),
                N("E3", "46367", 1)) { RowIndex = 3 }));
        var second = workbook.AddNewPart<WorksheetPart>();
        second.Worksheet = new Worksheet(new SheetData(
            new Row(new Cell { CellReference = "A1", DataType = CellValues.InlineString, InlineString = new InlineString(new Text("total")) }) { RowIndex = 1 },
            new Row(N("A2", "42")) { RowIndex = 2 }));
        workbook.Workbook.Append(new Sheets(
            new Sheet { Name = "First", SheetId = 1, Id = workbook.GetIdOfPart(first) },
            new Sheet { Name = "Second", SheetId = 2, Id = workbook.GetIdOfPart(second) }));
    }
}
