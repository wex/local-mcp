using DocumentFormat.OpenXml.Spreadsheet;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>Excel (.xlsx) import into the workspace (WP 8D): header, types, dates, strings, formulas, sheets.</summary>
public sealed class WorkspaceExcelTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static Task<WorkspaceTableInfo> ImportAsync(IWorkspace ws, ResolvedPath file, string table = "t", string? sheet = null, bool replace = false) =>
        ws.ImportAsync(table, file, FileFormat.Xlsx, replace, new ImportOptions { Sheet = sheet }, Ct);

    [Fact]
    public async Task Header_and_inferred_types()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("book.xlsx");
        new XlsxBuilder().Sheet(
            "Data",
            ["id", "name", "amount", "active", "when", "mixed", "big"],
            [1, "Alice", 1.5, true, new DateTime(2026, 1, 2), 1, 1e20],
            [2, "Bob", 2, false, new DateTime(2026, 3, 4), "two", 1],
            [3, null, -0.25, null, null, true, 2]).Save(file.FullPath);
        var ws = await fx.GetAsync();

        var table = await ImportAsync(ws, file, "people");

        Assert.Equal("people", table.Name);
        Assert.Equal(3, table.RowCount);
        Assert.Equal(["id", "name", "amount", "active", "when", "mixed", "big"], table.Columns.Select(c => c.Name));
        Assert.Equal(["BIGINT", "VARCHAR", "DOUBLE", "BOOLEAN", "TIMESTAMP", "VARCHAR", "DOUBLE"], table.Columns.Select(c => c.Type));

        var rows = (await ws.QueryAsync("SELECT id, name, amount, active, strftime(\"when\", '%Y-%m-%d') AS d, mixed FROM people ORDER BY id")).Rows;
        Assert.Equal("Alice", rows[0]["name"]!.GetValue<string>());
        Assert.Equal(1.5, rows[0]["amount"]!.GetValue<double>());
        Assert.True(rows[0]["active"]!.GetValue<bool>());
        Assert.Equal("2026-01-02", rows[0]["d"]!.GetValue<string>());
        Assert.Equal("2026-03-04", rows[1]["d"]!.GetValue<string>());
        Assert.Null(rows[2]["name"]);
        Assert.Null(rows[2]["d"]);
        Assert.Equal(["1", "two", "TRUE"], rows.Select(r => r["mixed"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Dates_come_from_the_cell_format()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("dates.xlsx");
        var at = new DateTime(2026, 12, 10, 13, 45, 30);
        new XlsxBuilder().Sheet(
            "S",
            ["builtin", "custom", "elapsed", "days", "red", "plain"],
            [XlsxBuilder.Styled(new DateTime(2026, 12, 10).ToOADate(), XlsxBuilder.DateStyle), XlsxBuilder.Styled(at.ToOADate(), XlsxBuilder.DateTimeStyle), XlsxBuilder.Styled(0.5, XlsxBuilder.ElapsedStyle), XlsxBuilder.Styled(1.5, XlsxBuilder.DaysStyle), XlsxBuilder.Styled(1000, XlsxBuilder.RedStyle), 46000]).Save(file.FullPath);
        var ws = await fx.GetAsync();

        var table = await ImportAsync(ws, file);

        Assert.Equal(["TIMESTAMP", "TIMESTAMP", "TIMESTAMP", "DOUBLE", "BIGINT", "BIGINT"], table.Columns.Select(c => c.Type));
        var row = Assert.Single((await ws.QueryAsync("SELECT builtin::VARCHAR AS b, custom::VARCHAR AS c, strftime(elapsed, '%H:%M:%S') AS e FROM t")).Rows);
        Assert.Equal("2026-12-10 00:00:00", row["b"]!.GetValue<string>());
        Assert.Equal("2026-12-10 13:45:30", row["c"]!.GetValue<string>());
        Assert.Equal("12:00:00", row["e"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_1904_date_system_is_honoured()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("mac.xlsx");

        // 2026-12-10 is serial 46366 in the 1900 system and 46366 - 1462 in the 1904 one.
        new XlsxBuilder { Date1904 = true }.Sheet("S", ["d"], [XlsxBuilder.Styled(46366 - 1462, XlsxBuilder.DateStyle)]).Save(file.FullPath);
        var ws = await fx.GetAsync();

        await ImportAsync(ws, file);

        Assert.Equal("2026-12-10", (await ws.ScalarAsync("SELECT strftime(d, '%Y-%m-%d') FROM t"))!.GetValue<string>());
    }

    [Fact]
    public async Task Shared_inline_and_rich_strings()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("strings.xlsx");
        var rich = new Cell
        {
            DataType = CellValues.InlineString,
            InlineString = new InlineString(new Run(new Text("ri")), new Run(new Text("ch")), new PhoneticRun(new Text("PHONETIC")) { BaseTextStartIndex = 0, EndingBaseIndex = 1 }),
        };
        new XlsxBuilder().Sheet(
            "S",
            ["shared", XlsxBuilder.Inline("inline header")],
            ["same", XlsxBuilder.Inline("  spaced  ")],
            ["same", rich]).Save(file.FullPath);
        var ws = await fx.GetAsync();

        var table = await ImportAsync(ws, file);

        Assert.Equal(["shared", "inline header"], table.Columns.Select(c => c.Name));
        var rows = (await ws.QueryAsync("SELECT * FROM t")).Rows;
        Assert.Equal(["same", "same"], rows.Select(r => r["shared"]!.GetValue<string>()));
        Assert.Equal(["  spaced  ", "rich"], rows.Select(r => r["inline header"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Formulas_give_their_cached_values_and_are_never_calculated()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("formulas.xlsx");
        new XlsxBuilder().Sheet(
            "S",
            ["n", "doubled", "text", "external", "uncached", "error"],
            [2, XlsxBuilder.Formula("A2*2", "4"), XlsxBuilder.Formula("\"a\"&\"b\"", "ab", CellValues.String), XlsxBuilder.Formula("[1]Sheet1!A1", "42"), XlsxBuilder.Formula("A2+1", null), XlsxBuilder.Error("#DIV/0!")],

            // A cached value that is not what the formula would give: the cache wins.
            [3, XlsxBuilder.Formula("A3*2", "100"), XlsxBuilder.Formula("NOW()", "then", CellValues.String), XlsxBuilder.Formula("[1]Sheet1!A2", "43"), null, 1]).Save(file.FullPath);
        var ws = await fx.GetAsync();

        var table = await ImportAsync(ws, file);

        Assert.Equal(["n", "doubled", "text", "external", "uncached", "error"], table.Columns.Select(c => c.Name));
        Assert.Equal(["BIGINT", "BIGINT", "VARCHAR", "BIGINT", "VARCHAR", "BIGINT"], table.Columns.Select(c => c.Type));
        var rows = (await ws.QueryAsync("SELECT * FROM t ORDER BY n")).Rows;
        Assert.Equal([4L, 100L], rows.Select(r => r["doubled"]!.GetValue<long>()));
        Assert.Equal(["ab", "then"], rows.Select(r => r["text"]!.GetValue<string>()));
        Assert.Equal([42L, 43L], rows.Select(r => r["external"]!.GetValue<long>()));
        Assert.All(rows, r => Assert.Null(r["uncached"]));
        Assert.Null(rows[0]["error"]);
    }

    [Fact]
    public async Task A_sheet_is_chosen_by_name_case_insensitively_and_the_first_by_default()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("sheets.xlsx");
        new XlsxBuilder()
            .Sheet("First", ["a"], [1])
            .Sheet("Second Sheet", ["b"], [2], [3])
            .Save(file.FullPath);
        var ws = await fx.GetAsync();

        Assert.Equal(["a"], (await ImportAsync(ws, file, "one")).Columns.Select(c => c.Name));
        var second = await ImportAsync(ws, file, "two", "second sheet");
        Assert.Equal(["b"], second.Columns.Select(c => c.Name));
        Assert.Equal(2, second.RowCount);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ImportAsync(ws, file, "three", "Third"));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal("The workbook has no sheet named 'Third'. Its sheets: 'First', 'Second Sheet'.", ex.Message);
        Assert.Equal(["one", "two"], (await ws.ListTablesAsync(Ct)).Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Header_names_are_made_safe_and_empty_rows_and_columns_are_left_out()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("messy.xlsx");
        new XlsxBuilder().Sheet(
            "S",
            [],
            [null, " Name ", null, "name", "x\ty", null, 7],
            [null, "a", 1, "b", "c", null, null],
            [],
            [null, null, null, null, null, null, null],
            [null, "d", 2, "e", "f", null, 9]).Save(file.FullPath);
        var ws = await fx.GetAsync();

        var table = await ImportAsync(ws, file);

        Assert.Equal(["Name", "column_3", "name_2", "x y", "7"], table.Columns.Select(c => c.Name));
        Assert.Equal(["VARCHAR", "BIGINT", "VARCHAR", "VARCHAR", "BIGINT"], table.Columns.Select(c => c.Type));
        Assert.Equal(2, table.RowCount);
    }

    [Fact]
    public async Task A_sheet_with_only_a_header_gives_an_empty_table_and_an_empty_sheet_is_USAGE()
    {
        await using var fx = new WorkspaceFixture();
        var header = fx.Resolve("header.xlsx");
        new XlsxBuilder().Sheet("S", ["a", "b"]).Save(header.FullPath);
        var empty = fx.Resolve("empty.xlsx");
        new XlsxBuilder().Sheet("Blank", [], []).Save(empty.FullPath);
        var ws = await fx.GetAsync();

        var table = await ImportAsync(ws, header);
        Assert.Equal(0, table.RowCount);
        Assert.Equal(["VARCHAR", "VARCHAR"], table.Columns.Select(c => c.Type));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ImportAsync(ws, empty, "e"));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("'Blank' has no data", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replace_rules_and_staging_tables_are_those_of_every_import()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("book.xlsx");
        new XlsxBuilder().Sheet("S", ["a"], [1], [2]).Save(file.FullPath);
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 42 AS old");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ImportAsync(ws, file));
        Assert.Equal(ErrorCode.Usage, ex.Code);

        var table = await ImportAsync(ws, file, replace: true);
        Assert.Equal(2, table.RowCount);
        Assert.Equal(1, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());

        // The session's other calls still work: the import released the gate.
        Assert.Equal(3, (await ws.ScalarAsync("SELECT sum(a) FROM t"))!.GetValue<long>());
    }

    [Fact]
    public async Task A_refused_workbook_keeps_the_old_table_and_leaves_no_staging_table()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("bad.xlsx");
        await File.WriteAllTextAsync(file.FullPath, "not a workbook", Ct);
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS x");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ImportAsync(ws, file, replace: true));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(["x"], Assert.Single(await ws.ListTablesAsync(Ct)).Columns.Select(c => c.Name));
        Assert.Equal(1, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
    }

    [Fact]
    public async Task Sheet_is_only_for_Excel()
    {
        await using var fx = new WorkspaceFixture();
        var csv = fx.Resolve("in.csv");
        await File.WriteAllTextAsync(csv.FullPath, "a\n1\n", Ct);
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", csv, FileFormat.Csv, false, new ImportOptions { Sheet = "S" }, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Reaching_the_workspace_size_cap_fails_and_keeps_nothing()
    {
        await using var fx = new WorkspaceFixture(new WorkspaceOptions { MaxBytesPerWorkspace = 2L * 1024 * 1024 }, WorkspaceEngineSettingsFor.SmallChecks);
        var file = fx.Resolve("big.xlsx");
        var rows = new object?[100_001][];
        rows[0] = ["id", "s"];
        for (var i = 1; i < rows.Length; i++)
        {
            rows[i] = [i, XlsxBuilder.Inline(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"))];
        }

        new XlsxBuilder().Sheet("S", rows).Save(file.FullPath);
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ImportAsync(ws, file, "big"));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Cancelling_stops_the_import_and_keeps_nothing()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("long.xlsx");
        var rows = new object?[20_001][];
        rows[0] = ["id"];
        for (var i = 1; i < rows.Length; i++)
        {
            rows[i] = [i];
        }

        new XlsxBuilder().Sheet("S", rows).Save(file.FullPath);
        var ws = await fx.GetAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ws.ImportAsync("t", file, FileFormat.Xlsx, false, ImportOptions.Default, cts.Token));

        Assert.Empty(await ws.ListTablesAsync(Ct));
        Assert.Equal(1, (await ws.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }
}

/// <summary>Engine settings for tests that need the size checked often.</summary>
internal static class WorkspaceEngineSettingsFor
{
    public static LocalMcp.Core.Workspace.WorkspaceEngineSettings SmallChecks { get; } = new() { SizeCheckRows = 64 };
}
