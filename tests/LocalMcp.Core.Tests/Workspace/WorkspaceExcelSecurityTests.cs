using System.Diagnostics;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>An .xlsx is an untrusted zip of XML (WP 8D): every refusal, and what is never followed.</summary>
public sealed class WorkspaceExcelSecurityTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static WorkspaceFixture With(XlsxLimits limits) =>
        new(settings: new WorkspaceEngineSettings { FileLimits = new FileImportLimits { Xlsx = limits } });

    private static async Task<LocalMcpException> RefusedAsync(WorkspaceFixture fx, ResolvedPath file, string expected)
    {
        var ws = await fx.GetAsync();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", file, FileFormat.Xlsx, false, ImportOptions.Default, Ct));
        Assert.True(ex.Code == ErrorCode.Usage, $"Expected USAGE, got {ex.Code}: {ex.Message}");
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fx.FolderPath, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await ws.ListTablesAsync(Ct));
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
        return ex;
    }

    private static ResolvedPath Workbook(WorkspaceFixture fx, string name = "book.xlsx", XlsxBuilder? builder = null)
    {
        var file = fx.Resolve(name);
        (builder ?? new XlsxBuilder().Sheet("S", ["a", "b"], [1, "x"])).Save(file.FullPath);
        return file;
    }

    [Fact]
    public async Task A_zip_bomb_is_refused_by_its_compression_ratio()
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx);
        XlsxBuilder.AddEntry(file.FullPath, "xl/media/image1.bin", 8 * 1024 * 1024);

        await RefusedAsync(fx, file, "far more than its packed size");
    }

    [Fact]
    public async Task Too_many_entries_are_refused()
    {
        await using var fx = With(new XlsxLimits { MaxEntries = 20 });
        var file = Workbook(fx);
        for (var i = 0; i < 20; i++)
        {
            XlsxBuilder.AddEntry(file.FullPath, $"xl/extra/{i}.bin", 10, 0x41);
        }

        await RefusedAsync(fx, file, "more parts than an import accepts (20)");
    }

    [Fact]
    public async Task An_oversize_entry_is_refused()
    {
        await using var fx = With(new XlsxLimits { MaxEntryBytes = 64 * 1024 });
        var rows = Enumerable.Range(0, 5000).Select(i => new object?[] { i, i * 2 }).Prepend(["a", "b"]).ToArray();
        var file = Workbook(fx, builder: new XlsxBuilder().Sheet("S", rows));

        await RefusedAsync(fx, file, "A part of the workbook unpacks to more than an import accepts (64 KiB)");
    }

    [Fact]
    public async Task Too_much_unpacked_data_in_all_is_refused()
    {
        await using var fx = With(new XlsxLimits { MaxTotalBytes = 8 * 1024 });
        var rows = Enumerable.Range(0, 500).Select(i => new object?[] { i, i * 2 }).Prepend(["a", "b"]).ToArray();
        var file = Workbook(fx, builder: new XlsxBuilder().Sheet("S", rows));

        await RefusedAsync(fx, file, "The workbook unpacks to more than an import accepts");
    }

    [Fact]
    public async Task A_file_that_is_not_a_zip_is_refused()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("text.xlsx");
        await File.WriteAllTextAsync(file.FullPath, "id,name\n1,x\n", Ct);

        await RefusedAsync(fx, file, "not an Excel .xlsx workbook");
    }

    [Fact]
    public async Task A_damaged_zip_is_refused()
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx);
        var bytes = await File.ReadAllBytesAsync(file.FullPath, Ct);
        await File.WriteAllBytesAsync(file.FullPath, bytes[..(bytes.Length / 2)], Ct);

        await RefusedAsync(fx, file, "not an Excel .xlsx workbook");
    }

    [Fact]
    public async Task An_encrypted_or_old_binary_workbook_is_refused()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("secret.xlsx");
        byte[] compoundFile = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[1024]];
        await File.WriteAllBytesAsync(file.FullPath, compoundFile, Ct);

        await RefusedAsync(fx, file, "encrypted (password-protected) or an old binary .xls");
    }

    [Fact]
    public async Task A_macro_enabled_workbook_is_refused_whatever_its_name()
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx, "renamed.xlsx", new XlsxBuilder { Type = DocumentFormat.OpenXml.SpreadsheetDocumentType.MacroEnabledWorkbook }.Sheet("S", ["a"], [1]));

        await RefusedAsync(fx, file, "macro-enabled");
    }

    [Fact]
    public async Task Too_many_columns_are_refused_at_Excels_limit()
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx, builder: new XlsxBuilder().SheetRows("S", new Row(XlsxBuilder.Raw("A1", "1"), XlsxBuilder.Raw("XFE1", "2")) { RowIndex = 1 }));

        await RefusedAsync(fx, file, "more columns than an import accepts (16,384)");
    }

    [Fact]
    public async Task Too_many_columns_are_refused_at_a_lower_cap()
    {
        await using var fx = With(new XlsxLimits { MaxColumns = 3 });
        var file = Workbook(fx, builder: new XlsxBuilder().Sheet("S", ["a", "b", "c", "d"]));

        await RefusedAsync(fx, file, "more columns than an import accepts (3)");
    }

    [Fact]
    public async Task Too_many_rows_are_refused_at_Excels_limit()
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx, builder: new XlsxBuilder().SheetRows(
            "S",
            new Row(XlsxBuilder.Raw("A1", "1")) { RowIndex = 1 },
            new Row(XlsxBuilder.Raw("A1048577", "2")) { RowIndex = 1_048_577 }));

        await RefusedAsync(fx, file, "more rows than an import accepts (1,048,576)");
    }

    [Fact]
    public async Task A_cell_with_more_text_than_Excel_allows_is_refused()
    {
        await using var fx = new WorkspaceFixture();
        var inline = Workbook(fx, "inline.xlsx", new XlsxBuilder().Sheet("S", ["a"], [XlsxBuilder.Inline(new string('x', 32_768))]));
        await RefusedAsync(fx, inline, "more text than an import accepts (32,767 characters)");

        var shared = Workbook(fx, "shared.xlsx", new XlsxBuilder().Sheet("S", ["a"], [new string('y', 40_000)]));
        await RefusedAsync(fx, shared, "more text than an import accepts (32,767 characters)");
    }

    [Fact]
    public async Task Shared_strings_are_capped_by_count_and_size()
    {
        await using (var fx = With(new XlsxLimits { MaxSharedStrings = 2 }))
        {
            await RefusedAsync(fx, Workbook(fx, builder: new XlsxBuilder().Sheet("S", ["a"], ["x"], ["y"])), "more shared strings than an import accepts (2)");
        }

        await using (var fx = With(new XlsxLimits { MaxSharedStringChars = 10 }))
        {
            await RefusedAsync(fx, Workbook(fx, builder: new XlsxBuilder().Sheet("S", ["header"], ["values"])), "shared strings hold more text than an import accepts (10 characters)");
        }
    }

    [Theory]
    [InlineData("xl/worksheets/sheet1.xml")]
    [InlineData("xl/sharedStrings.xml")]
    [InlineData("xl/workbook.xml")]
    [InlineData("[Content_Types].xml")]
    [InlineData("_rels/.rels")]
    public async Task A_DTD_is_refused_and_never_resolved(string entry)
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx);
        var secret = Path.Combine(fx.OutsidePath, "secret.txt");
        await File.WriteAllTextAsync(secret, "SECRET-CONTENT", Ct);
        XlsxBuilder.ChangeEntry(file.FullPath, entry, xml =>
        {
            var declaration = xml.IndexOf("?>", StringComparison.Ordinal) + 2;
            var root = xml.IndexOf('<', declaration);
            var name = xml[(root + 1)..xml.IndexOfAny([' ', '>'], root)];
            return xml[..declaration] + $"<!DOCTYPE {name} [<!ENTITY secret SYSTEM \"{new Uri(secret).AbsoluteUri}\">]>" + xml[declaration..];
        });

        var ex = await RefusedAsync(fx, file, "DTD");
        Assert.DoesNotContain("SECRET-CONTENT", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task External_relationships_and_links_are_never_followed()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("links.xlsx");
        new XlsxBuilder().Sheet("S", ["a", "linked"], [1, XlsxBuilder.Formula("[1]Sheet1!A1", "42")]).Save(file.FullPath);
        using (var document = SpreadsheetDocument.Open(file.FullPath, true))
        {
            // 192.0.2.0/24 is reserved for documentation: following either would hang or fail.
            var sheet = document.WorkbookPart!.WorksheetParts.First();
            sheet.AddHyperlinkRelationship(new Uri("http://192.0.2.1/payload"), true);
            document.WorkbookPart.AddExternalRelationship(
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/externalLinkPath",
                new Uri(@"\\192.0.2.1\share\other.xlsx", UriKind.Absolute));
        }

        var ws = await fx.GetAsync();
        var started = Stopwatch.StartNew();
        var table = await ws.ImportAsync("t", file, FileFormat.Xlsx, false, ImportOptions.Default, Ct);

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), "The import must not wait for a network path.");
        Assert.Equal(["a", "linked"], table.Columns.Select(c => c.Name));
        Assert.Equal(42, (await ws.ScalarAsync("SELECT linked FROM t"))!.GetValue<long>());
    }

    [Fact]
    public async Task Cells_out_of_order_and_missing_shared_strings_are_refused_as_damaged()
    {
        await using var fx = new WorkspaceFixture();
        var order = Workbook(fx, "order.xlsx", new XlsxBuilder().SheetRows("S", new Row(XlsxBuilder.Raw("B1", "1"), XlsxBuilder.Raw("A1", "2")) { RowIndex = 1 }));
        await RefusedAsync(fx, order, "the cells of a row are not in order");

        var rows = Workbook(fx, "rows.xlsx", new XlsxBuilder().SheetRows("S", new Row(XlsxBuilder.Raw("A2", "1")) { RowIndex = 2 }, new Row(XlsxBuilder.Raw("A1", "2")) { RowIndex = 1 }));
        await RefusedAsync(fx, rows, "its rows are not in order");

        var missing = Workbook(fx, "missing.xlsx", new XlsxBuilder().Sheet("S", ["a"], [new Cell { DataType = CellValues.SharedString, CellValue = new CellValue("7") }]));
        await RefusedAsync(fx, missing, "a shared string that does not exist");
    }

    [Fact]
    public async Task Agent_sql_still_cannot_read_the_workbook_after_an_import()
    {
        await using var fx = new WorkspaceFixture();
        var file = Workbook(fx);
        var ws = await fx.GetAsync();
        await ws.ImportAsync("t", file, FileFormat.Xlsx, false, ImportOptions.Default, Ct);

        var path = file.FullPath.Replace("'", "''", StringComparison.Ordinal);
        await ws.FailsAsync($"SELECT * FROM read_blob('{path}')", ErrorCode.QueryError);
        await ws.FailsAsync($"SELECT * FROM read_text('{path}')", ErrorCode.QueryError);
        await ws.FailsAsync("INSTALL excel", ErrorCode.QueryError);
    }
}
