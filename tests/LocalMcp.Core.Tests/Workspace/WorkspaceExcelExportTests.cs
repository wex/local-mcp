using System.IO.Compression;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace;
using LocalMcp.Core.Workspace.Excel;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>
/// Excel (.xlsx) export from the workspace (WP 11E): types, the round trip through the xlsx
/// import, text that looks like a formula, cleaned and cut cells, Excel's caps, sheet names,
/// overwriting, a large streamed export, cancellation and the lockdown.
/// </summary>
public sealed class WorkspaceExcelExportTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static WorkspaceFixture With(XlsxExportLimits limits) =>
        new(settings: WorkspaceEngineSettings.Default with { XlsxExport = limits });

    private static Task<ExportResult> ExportAsync(IWorkspace ws, string sql, ResolvedPath file, string? sheet = null) =>
        ws.ExportAsync(sql, [], file, FileFormat.Xlsx, new ExportOptions { Sheet = sheet }, Ct);

    private static void AssertExcel(ExportResult result, string sheet, long cut, long cleaned)
    {
        Assert.Equal(sheet, result.Sheet);
        Assert.Equal(cut, result.CellsCut);
        Assert.Equal(cleaned, result.CellsCleaned);
    }

    private static Task<WorkspaceTableInfo> ImportAsync(IWorkspace ws, ResolvedPath file, string table = "back", string? sheet = null) =>
        ws.ImportAsync(table, file, FileFormat.Xlsx, true, new ImportOptions { Sheet = sheet }, Ct);

    private static string SheetXml(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }

    private static string Text(JsonNode? node) => node!.GetValue<string>();

    [Fact]
    public async Task Types_round_trip_through_the_xlsx_import()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("""
            CREATE TABLE src AS SELECT * FROM (VALUES
              (1, -5::TINYINT, 250::UTINYINT, 4000000000::UINTEGER, 9007199254740992::BIGINT, 1.5::DOUBLE, 0.25::FLOAT,
               1.25::DECIMAL(10,2), 12345678901234567.89::DECIMAL(38,2), 123456789012345::DECIMAL(18,0), true,
               DATE '2026-12-14', TIMESTAMP '2026-12-14 13:45:30.25', TIMESTAMPTZ '2026-12-14 13:45:30+02:00', TIME '13:45:30',
               'Hyvää päivää', [1, 2], {'k': 'v', 'n': 1}, MAP {'a': 1}, 'a1b2c3d4-0000-0000-0000-000000000001'::UUID,
               'AB'::BLOB, INTERVAL 3 DAYS, '{"j": [1, "ä"]}'::JSON),
              (2, NULL, NULL, NULL, 9007199254740993, NULL, NULL,
               NULL, NULL, NULL, false,
               NULL, NULL, NULL, NULL,
               NULL, NULL, NULL, NULL, NULL,
               NULL, NULL, NULL)
            ) t(id, tiny, utiny, uint, big, dbl, flt, dec_small, dec_big, dec_15, flag, d, ts, tstz, tm, txt, list, struct, map, uuid, blob, iv, js)
            """);
        var file = fx.Resolve("types.xlsx");

        var outcome = await ExportAsync(ws, "SELECT * FROM src ORDER BY id", file);

        Assert.Equal(2, outcome.RowCount);
        Assert.Equal(FileFormat.Xlsx, outcome.Format);
        Assert.Equal("shared/types.xlsx", outcome.Path);
        Assert.Equal(new FileInfo(file.FullPath).Length, outcome.Bytes);
        AssertExcel(outcome, "Sheet1", 0, 0);

        var back = await ImportAsync(ws, file);
        Assert.Equal(
            "id BIGINT, tiny BIGINT, utiny BIGINT, uint BIGINT, big VARCHAR, dbl DOUBLE, flt DOUBLE, dec_small DOUBLE, dec_big VARCHAR, dec_15 BIGINT, flag BOOLEAN, "
            + "d TIMESTAMP, ts TIMESTAMP, tstz TIMESTAMP, tm VARCHAR, txt VARCHAR, list VARCHAR, struct VARCHAR, map VARCHAR, uuid VARCHAR, blob VARCHAR, iv VARCHAR, js VARCHAR",
            string.Join(", ", back.Columns.Select(c => c.Name + " " + c.Type)));
        Assert.Equal(2, back.RowCount);

        var rows = (await ws.QueryAsync("""
            SELECT *, strftime(d, '%Y-%m-%d %H:%M:%S') AS d_text, strftime(ts, '%Y-%m-%d %H:%M:%S.%g') AS ts_text,
                   strftime(tstz, '%Y-%m-%d %H:%M:%S') AS tstz_text
            FROM back ORDER BY id
            """)).Rows;
        var first = rows[0];
        Assert.Equal(-5, first["tiny"]!.GetValue<long>());
        Assert.Equal(250, first["utiny"]!.GetValue<long>());
        Assert.Equal(4000000000, first["uint"]!.GetValue<long>());
        Assert.Equal("9007199254740992", Text(first["big"]));
        Assert.Equal(1.5, first["dbl"]!.GetValue<double>());
        Assert.Equal(0.25, first["flt"]!.GetValue<double>());
        Assert.Equal(1.25, first["dec_small"]!.GetValue<double>());
        Assert.Equal("12345678901234567.89", Text(first["dec_big"]));
        Assert.Equal(123456789012345, first["dec_15"]!.GetValue<long>());
        Assert.True(first["flag"]!.GetValue<bool>());
        Assert.Equal("2026-12-14 00:00:00", Text(first["d_text"]));
        Assert.Equal("2026-12-14 13:45:30.250", Text(first["ts_text"]));
        Assert.Equal("2026-12-14 11:45:30", Text(first["tstz_text"]));
        Assert.StartsWith("13:45:30", Text(first["tm"]), StringComparison.Ordinal);
        Assert.Equal("Hyvää päivää", Text(first["txt"]));
        Assert.Equal("[1,2]", Text(first["list"]));
        Assert.Equal("""{"k":"v","n":1}""", Text(first["struct"]));
        Assert.Equal("""{"a":1}""", Text(first["map"]));
        Assert.Equal("a1b2c3d4-0000-0000-0000-000000000001", Text(first["uuid"]));
        Assert.Equal("QUI=", Text(first["blob"]));
        Assert.Equal("P3D", Text(first["iv"]));
        Assert.Equal("""{"j": [1, "ä"]}""", Text(first["js"]));

        var second = rows[1];
        Assert.Equal("9007199254740993", Text(second["big"]));
        Assert.False(second["flag"]!.GetValue<bool>());
        foreach (var column in new[] { "tiny", "dbl", "dec_small", "dec_big", "d", "ts", "tstz", "tm", "txt", "list", "struct", "map", "uuid", "blob", "iv", "js" })
        {
            Assert.Null(second[column]);
        }

        // NULL is no cell at all: row 3 (the second data row) has only id, big and flag.
        var xml = SheetXml(file.FullPath);
        var row3 = xml[xml.IndexOf("<x:row r=\"3\"", StringComparison.Ordinal)..];
        row3 = row3[..(row3.IndexOf("</x:row>", StringComparison.Ordinal) + 8)];
        Assert.Equal(3, row3.Split("<x:c ").Length - 1);
    }

    [Fact]
    public async Task Numbers_dates_and_text_that_Excel_cannot_hold_exactly_are_text()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("edge.xlsx");

        await ExportAsync(ws, """
            SELECT 'NaN'::DOUBLE AS nan, 'inf'::DOUBLE AS inf, '-inf'::FLOAT AS ninf, 1.5::FLOAT AS f,
                   DATE '1850-06-01' AS old_date, TIMESTAMP '1899-12-31 23:00:00' AS old_ts, 'infinity'::TIMESTAMP AS inf_ts,
                   DATE '1900-01-01' AS first_day, DATE '1900-03-01' AS march, -9007199254740992::BIGINT AS min_exact,
                   170141183460469231731687303715884105727::HUGEINT AS huge, 18446744073709551615::UBIGINT AS ubig,
                   0.000000000000000000001::DECIMAL(38,30) AS tiny_dec, 1234567890.12345::DECIMAL(18,5) AS dec15,
                   1234567890.123456::DECIMAL(18,6) AS dec16
            """, file);

        var back = await ImportAsync(ws, file);
        var types = back.Columns.ToDictionary(c => c.Name, c => c.Type);
        var row = Assert.Single((await ws.QueryAsync("SELECT *, strftime(first_day, '%Y-%m-%d') AS fd, strftime(march, '%Y-%m-%d') AS md FROM back")).Rows);
        Assert.Equal("NaN", Text(row["nan"]));
        Assert.Equal("Infinity", Text(row["inf"]));
        Assert.Equal("-Infinity", Text(row["ninf"]));
        Assert.Equal(1.5, row["f"]!.GetValue<double>());
        Assert.Equal("1850-06-01", Text(row["old_date"]));
        Assert.Equal("1899-12-31T23:00:00", Text(row["old_ts"]));
        Assert.Equal("infinity", Text(row["inf_ts"]));
        Assert.Equal("1900-01-01", Text(row["fd"]));
        Assert.Equal("1900-03-01", Text(row["md"]));
        Assert.Equal("BIGINT", types["min_exact"]);
        Assert.Equal("-9007199254740992", Text(row["min_exact"])); // BIGINT beyond JSON's safe integers
        Assert.Equal("170141183460469231731687303715884105727", Text(row["huge"]));
        Assert.Equal("18446744073709551615", Text(row["ubig"]));
        Assert.Equal("DOUBLE", types["tiny_dec"]);
        Assert.Equal(1e-21, row["tiny_dec"]!.GetValue<double>());
        Assert.Equal(1234567890.12345, row["dec15"]!.GetValue<double>());
        Assert.Equal("1234567890.123456", Text(row["dec16"]));
    }

    [Fact]
    public async Task Text_that_looks_like_a_formula_stays_text()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("formulas.xlsx");

        await ExportAsync(ws, "SELECT '=1+1' AS a, '@SUM(A1)' AS b, '+cmd|'' /C calc''!A0' AS c, '-2+3' AS d, '=HYPERLINK(\"http://x\")' AS \"=e\"", file);

        var xml = SheetXml(file.FullPath);
        Assert.DoesNotContain("<x:f", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<f>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<x:v>", xml, StringComparison.Ordinal);
        Assert.Contains("<x:c r=\"A2\" t=\"inlineStr\"><x:is><x:t>=1+1</x:t></x:is></x:c>", xml, StringComparison.Ordinal);
        Assert.Contains("<x:c r=\"E1\" s=\"1\" t=\"inlineStr\"><x:is><x:t>=e</x:t></x:is></x:c>", xml, StringComparison.Ordinal);

        await ImportAsync(ws, file);
        var row = Assert.Single((await ws.QueryAsync("SELECT * FROM back")).Rows);
        Assert.Equal("=1+1", Text(row["a"]));
        Assert.Equal("@SUM(A1)", Text(row["b"]));
        Assert.Equal("+cmd|' /C calc'!A0", Text(row["c"]));
        Assert.Equal("-2+3", Text(row["d"]));
        Assert.Equal("=HYPERLINK(\"http://x\")", Text(row["=e"]));
    }

    [Fact]
    public async Task The_workbook_is_valid_with_a_bold_frozen_header_and_widths()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("valid.xlsx");

        await ExportAsync(ws, "SELECT 1 AS id, 'x' AS a_rather_long_column_name, DATE '2026-12-14' AS d, TIMESTAMP '2026-12-14 10:00' AS ts, true AS ok, ' padded ' AS p", file, "Sales 2026");

        using var document = SpreadsheetDocument.Open(file.FullPath, false);
        var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(document, Ct).Select(e => e.Description + " at " + e.Path?.XPath).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));

        var workbook = document.WorkbookPart!;
        Assert.Equal("Sales 2026", workbook.Workbook!.Sheets!.Elements<Sheet>().Single().Name!.Value);
        var worksheet = workbook.WorksheetParts.Single().Worksheet!;
        var pane = worksheet.Descendants<Pane>().Single();
        Assert.Equal(PaneStateValues.Frozen, pane.State!.Value);
        Assert.Equal(1, pane.VerticalSplit!.Value);
        Assert.Equal("A1:F2", worksheet.GetFirstChild<SheetDimension>()!.Reference!.Value);

        var widths = worksheet.Descendants<Column>().Select(c => c.Width!.Value).ToList();
        Assert.Equal(6, widths.Count);
        Assert.True(widths[1] > widths[0], "A long header gets a wider column.");
        Assert.True(widths[3] >= 20, "A date-time column fits its value.");

        var styles = workbook.WorkbookStylesPart!.Stylesheet!;
        var formats = styles.CellFormats!.Elements<CellFormat>().ToList();
        var header = worksheet.Descendants<Row>().First().Elements<Cell>().ToList();
        Assert.All(header, c => Assert.NotNull(styles.Fonts!.Elements<Font>().ElementAt((int)formats[(int)c.StyleIndex!.Value].FontId!.Value).Bold));
        var data = worksheet.Descendants<Row>().ElementAt(1).Elements<Cell>().ToList();
        Assert.Equal(CellValues.Boolean, data[4].DataType!.Value);
        Assert.Equal("1", data[4].CellValue!.Text);
        Assert.Equal(" padded ", data[5].InlineString!.Text!.Text);
        var numberFormats = styles.NumberingFormats!.Elements<NumberingFormat>().ToDictionary(n => n.NumberFormatId!.Value, n => n.FormatCode!.Value);
        Assert.Equal("yyyy-mm-dd", numberFormats[formats[(int)data[2].StyleIndex!.Value].NumberFormatId!.Value]);
        Assert.Equal("yyyy-mm-dd hh:mm:ss", numberFormats[formats[(int)data[3].StyleIndex!.Value].NumberFormatId!.Value]);
        Assert.Equal("46370", data[2].CellValue!.Text);
    }

    [Fact]
    public async Task Characters_XML_does_not_allow_are_removed_and_counted()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("clean.xlsx");

        var outcome = await ExportAsync(
            ws,
            "SELECT 'a' || chr(1) || 'b' AS x, chr(65535) || 'c' || chr(31) AS y, 'tab' || chr(9) || 'nl' || chr(10) AS w, "
            + "'id_x0041_ and _x005F_' AS esc, 'ok' AS \"head\u0002er\"",
            file);

        AssertExcel(outcome, "Sheet1", 0, 3);
        var xml = SheetXml(file.FullPath);
        Assert.Contains("id_x005F_x0041_ and _x005F_x005F_", xml, StringComparison.Ordinal);

        await ImportAsync(ws, file);
        var row = Assert.Single((await ws.QueryAsync("SELECT * FROM back")).Rows);
        Assert.Equal("ab", Text(row["x"]));
        Assert.Equal("c", Text(row["y"]));
        Assert.Equal("tab\tnl\n", Text(row["w"]));
        Assert.Equal("id_x0041_ and _x005F_", Text(row["esc"]));
        Assert.Equal("ok", Text(row["header"]));
    }

    [Fact]
    public async Task Text_over_32767_characters_is_cut_and_counted()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("long.xlsx");

        var outcome = await ExportAsync(ws, "SELECT repeat('x', 40000) AS long, repeat('y', 32767) AS exact, repeat('z', 40000) AS long2 FROM range(2)", file);

        AssertExcel(outcome, "Sheet1", 4, 0);
        await ImportAsync(ws, file);
        var row = (await ws.QueryAsync("SELECT length(long) AS a, length(exact) AS b, length(long2) AS c FROM back")).Rows[0];
        Assert.Equal(32767, row["a"]!.GetValue<long>());
        Assert.Equal(32767, row["b"]!.GetValue<long>());
        Assert.Equal(32767, row["c"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("1234😀", 5, "1234", true)]
    [InlineData("12😀", 4, "12😀", false)]
    [InlineData("abcdef", 3, "abc", true)]
    [InlineData("_x0041_", 20, "_x005F_x0041_", false)]
    [InlineData("_x0041_", 10, "_x00", true)]
    [InlineData("ab_x0041_", 10, "ab_x", true)]
    [InlineData("_x0041_x_X12g_", 20, "_x005F_x0041_x_X12g_", false)]
    public void Prepare_cleans_cuts_and_escapes(string text, int maxChars, string expected, bool cut)
    {
        var prepared = XlsxSheetWriter.Prepare(text, maxChars, new System.Text.StringBuilder(), out var cleaned, out var wasCut);

        Assert.Equal(expected, prepared);
        Assert.Equal(cut, wasCut);
        Assert.False(cleaned);
        Assert.True(prepared.Length <= maxChars);
    }

    [Fact]
    public void Prepare_removes_what_XML_does_not_allow_and_keeps_surrogate_pairs()
    {
        var prepared = XlsxSheetWriter.Prepare("a\u0000b\uFFFE\uD800c\uDC00d\uD83D\uDE00\u0008", 100, new System.Text.StringBuilder(), out var cleaned, out var cut);

        Assert.Equal("abcd\uD83D\uDE00", prepared);
        Assert.True(cleaned);
        Assert.False(cut);
    }

    [Theory]
    [InlineData("_x0041_", "A")]
    [InlineData("_x005F_x0041_", "_x0041_")]
    [InlineData("a_x000D__x000a_b", "a\r\nb")]
    [InlineData("_x0000_ _xD800_ _x12_", "_x0000_ _xD800_ _x12_")]
    public void Import_decodes_Excel_escapes(string written, string shown) =>
        Assert.Equal(shown, XlsxWorkbook.Unescape(written));

    [Theory]
    [InlineData(1900, 1, 1, 1)]
    [InlineData(1900, 2, 28, 59)]
    [InlineData(1900, 3, 1, 61)]
    [InlineData(2026, 12, 10, 46366)]
    [InlineData(9999, 12, 31, 2958465)]
    public void Serial_dates_match_Excel_and_the_import(int year, int month, int day, double serial)
    {
        var date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);

        Assert.Equal(serial, XlsxExportValues.ToSerial(date));
        Assert.Equal(date, XlsxWorkbook.FromSerial(serial, date1904: false));
        Assert.Null(XlsxExportValues.ToSerial(new DateTime(1899, 12, 31, 23, 59, 59, DateTimeKind.Unspecified)));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("-0.00120", 2)]
    [InlineData("1.50", 2)]
    [InlineData("100000000000000000000", 1)]
    [InlineData("123456789012345", 15)]
    [InlineData("1234567890.123456", 16)]
    [InlineData("0.000000000000000000001000000000", 1)]
    public void Significant_digits(string exact, int digits) =>
        Assert.Equal(digits, XlsxExportValues.SignificantDigits(exact));

    [Theory]
    [InlineData(1, "A")]
    [InlineData(26, "Z")]
    [InlineData(27, "AA")]
    [InlineData(702, "ZZ")]
    [InlineData(703, "AAA")]
    [InlineData(16384, "XFD")]
    public void Column_letters(int column, string letters) =>
        Assert.Equal(letters, XlsxSheetWriter.ColumnLetters(column));

    [Fact]
    public async Task More_rows_than_a_sheet_holds_is_LIMIT_EXCEEDED_before_anything_is_written()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("big.xlsx");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, "SELECT * FROM range(1048576)", file));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Contains("1,048,576 rows", ex.Message, StringComparison.Ordinal);
        Assert.Contains("1,048,575", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
    }

    [Fact]
    public async Task More_columns_than_a_sheet_holds_is_LIMIT_EXCEEDED_before_anything_is_written()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("wide.xlsx");
        var columns = string.Join(", ", Enumerable.Range(1, 16_385).Select(i => $"0 AS c{i}"));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, "SELECT " + columns, file));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Contains("16,385 columns", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
    }

    [Fact]
    public async Task The_caps_hold_at_their_exact_values()
    {
        await using var fx = With(new XlsxExportLimits { MaxDataRows = 10, MaxColumns = 3 });
        var ws = await fx.GetAsync();

        Assert.Equal(10, (await ExportAsync(ws, "SELECT i, i AS j, i AS k FROM range(10) t(i)", fx.Resolve("ok.xlsx"))).RowCount);
        Assert.Equal(ErrorCode.LimitExceeded, (await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, "SELECT i FROM range(11) t(i)", fx.Resolve("rows.xlsx")))).Code);
        Assert.Equal(ErrorCode.LimitExceeded, (await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, "SELECT 1 AS a, 2 AS b, 3 AS c, 4 AS d", fx.Resolve("cols.xlsx")))).Code);

        Assert.Equal(["ok.xlsx"], Directory.GetFiles(fx.FolderPath).Select(Path.GetFileName));
        Assert.Equal(10, (await ImportAsync(ws, fx.Resolve("ok.xlsx"))).RowCount);
    }

    [Theory]
    [InlineData("Sales 2026")]
    [InlineData("Ääkköset")]
    [InlineData("1234567890123456789012345678901")]
    [InlineData("it's")]
    [InlineData("😀 data")]
    public async Task A_valid_sheet_name_names_the_sheet(string sheet)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("named.xlsx");

        var outcome = await ExportAsync(ws, "SELECT 42 AS answer", file, sheet);

        Assert.Equal(sheet, outcome.Sheet);
        await ImportAsync(ws, file, sheet: sheet);
        Assert.Equal(42, (await ws.ScalarAsync("SELECT answer FROM back"))!.GetValue<long>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345678901234567890123456789012")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a[1]")]
    [InlineData("a:b")]
    [InlineData("a*")]
    [InlineData("a?")]
    [InlineData("History")]
    [InlineData("HISTORY")]
    [InlineData("'quoted")]
    [InlineData("quoted'")]
    [InlineData("tab\tname")]
    [InlineData("bad\uFFFF")]
    public async Task An_invalid_sheet_name_is_USAGE_and_nothing_is_written(string sheet)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, "SELECT 1 AS x", fx.Resolve("out.xlsx"), sheet));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("cannot be an Excel sheet name", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));
    }

    [Fact]
    public async Task A_sheet_name_for_another_format_is_USAGE()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync("SELECT 1 AS x", [], fx.Resolve("out.csv"), FileFormat.Csv, new ExportOptions { Sheet = "Data" }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("'sheet' applies only to Excel", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));

        // Other formats report no Excel fields.
        var csv = await ws.ExportAsync("SELECT 1 AS x", [], fx.Resolve("out.csv"), FileFormat.Csv, ExportOptions.Default, Ct);
        Assert.Null(csv.Sheet);
        Assert.Null(csv.CellsCut);
        Assert.Null(csv.CellsCleaned);
    }

    [Fact]
    public async Task The_contract_method_writes_Sheet1()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("plain.xlsx");

        var result = await ws.ExportAsync("SELECT 1 AS x", [], file, FileFormat.Xlsx, Ct);

        Assert.Equal(1, result.RowCount);
        AssertExcel(result, "Sheet1", 0, 0);
        Assert.Equal(1, (await ImportAsync(ws, file, sheet: "Sheet1")).RowCount);
    }

    [Fact]
    public async Task Overwrite_rules_are_those_of_the_other_formats()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var target = fx.Resolve("out.xlsx");
        await File.WriteAllTextAsync(target.FullPath, "someone else's", Ct);

        // Resolved without overwrite, but the file is there: it was created after the check.
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, "SELECT 1 AS x", target));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("was created by someone else", ex.Message, StringComparison.Ordinal);
        Assert.Equal("someone else's", await File.ReadAllTextAsync(target.FullPath, Ct));
        Assert.Single(Directory.GetFiles(fx.FolderPath));

        await ExportAsync(ws, "SELECT 2 AS x", fx.Resolve("out.xlsx", overwrite: true));
        Assert.Single(Directory.GetFiles(fx.FolderPath));
        await ImportAsync(ws, target);
        Assert.Equal(2, (await ws.ScalarAsync("SELECT x FROM back"))!.GetValue<long>());
    }

    [Fact]
    public async Task A_large_export_streams_200000_rows()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("large.xlsx");
        await ws.QueryAsync("""
            CREATE TABLE src AS
            SELECT i AS id, 'row ' || i AS name, i * 0.5 AS half, DATE '2026-01-01' + (i % 365)::INTEGER AS d, i % 2 = 0 AS even
            FROM range(200000) t(i)
            """);

        var outcome = await ExportAsync(ws, "SELECT * FROM src ORDER BY id", file);

        Assert.Equal(200_000, outcome.RowCount);
        var back = await ImportAsync(ws, file);
        Assert.Equal(200_000, back.RowCount);
        Assert.Equal(0, (await ws.ScalarAsync("""
            SELECT count(*) FROM (
              SELECT id, name, half::DOUBLE AS half, d::TIMESTAMP AS d, even FROM src
              EXCEPT SELECT id, name, half, d, even FROM back)
            """))!.GetValue<long>());
    }

    [Fact]
    public void The_sheet_is_written_to_the_output_as_it_goes()
    {
        // A write-only stream that cannot seek: nothing can be buffered and patched later, and
        // the bytes must reach it while rows are still being written.
        using var output = new CountingStream();
        long atHalf;
        using (var sheet = XlsxSheetWriter.Create(output, "S", [new XlsxColumn("id", XlsxColumnFormat.General), new XlsxColumn("name", XlsxColumnFormat.General)], 200_000, XlsxExportLimits.Default))
        {
            atHalf = 0;
            for (var i = 1; i <= 200_000; i++)
            {
                sheet.StartRow();
                sheet.WriteNumber(0, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sheet.WriteText(1, "row " + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + Guid.NewGuid().ToString("N"));
                sheet.EndRow();
                if (i == 100_000)
                {
                    atHalf = output.Written;
                }
            }

            sheet.Complete();
        }

        Assert.True(output.Written > 1_000_000, $"Only {output.Written} bytes were written.");
        Assert.True(atHalf > output.Written / 3, $"{atHalf} of {output.Written} bytes had been written half-way.");
    }

    [Fact]
    public async Task Cancelling_mid_write_leaves_no_file_and_no_staging_table()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var file = fx.Resolve("cancelled.xlsx");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var export = ws.ExportAsync("SELECT i, repeat('x', 100) || i AS t FROM range(1000000) t(i)", [], file, FileFormat.Xlsx, ExportOptions.Default, cts.Token);
        while (!export.IsCompleted && Directory.GetFiles(fx.FolderPath, "*.tmp").Length == 0)
        {
            await Task.Delay(5, Ct);
        }

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
    }

    [Fact]
    public async Task After_an_Excel_export_agent_sql_is_still_locked()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS a");
        var target = fx.Resolve("out.xlsx");
        var literal = "'" + target.FullPath.Replace("'", "''", StringComparison.Ordinal) + "'";

        // The export's own query cannot read the file it is about to write.
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExportAsync(ws, $"SELECT * FROM read_text({literal})", target));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fx.FolderPath));

        await ExportAsync(ws, "SELECT * FROM t", target);

        await ws.FailsAsync($"COPY t TO {literal}", ErrorCode.QueryError);
        await ws.FailsAsync($"SELECT * FROM read_text({literal})", ErrorCode.QueryError);
        await ws.FailsAsync($"SELECT * FROM read_blob({literal})", ErrorCode.QueryError);
        Assert.Equal("false", (await ws.ScalarAsync("SELECT current_setting('enable_external_access')::VARCHAR"))!.GetValue<string>());
    }

    [Fact]
    public async Task Temp_tables_survive_an_Excel_export()
    {
        // Excel export never reopens the instance in file mode, unlike the other formats.
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TEMP TABLE scratch AS SELECT 7 AS x");

        await ExportAsync(ws, "SELECT * FROM scratch", fx.Resolve("temp.xlsx"));

        Assert.Equal(7, (await ws.ScalarAsync("SELECT x FROM scratch"))!.GetValue<long>());
    }

    /// <summary>A write-only, non-seekable stream that counts and drops what is written.</summary>
    private sealed class CountingStream : Stream
    {
        public long Written { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Written += count;

        public override void Write(ReadOnlySpan<byte> buffer) => Written += buffer.Length;
    }
}
