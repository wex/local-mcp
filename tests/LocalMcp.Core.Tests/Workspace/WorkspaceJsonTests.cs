using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>JSON and NDJSON import and export (WP 8D), and the caps on JSON files.</summary>
public sealed class WorkspaceJsonTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static async Task<ResolvedPath> WriteAsync(WorkspaceFixture fx, string name, string content)
    {
        var file = fx.Resolve(name);
        await File.WriteAllTextAsync(file.FullPath, content, new UTF8Encoding(false), Ct);
        return file;
    }

    [Fact]
    public async Task An_array_of_objects_becomes_rows_with_nested_STRUCT_and_LIST_columns()
    {
        await using var fx = new WorkspaceFixture();
        var file = await WriteAsync(fx, "orders.json", """
            [
              {"id": 1, "customer": {"name": "Alice", "city": "Oulu"}, "tags": ["a", "b"], "total": 10.5, "paid": true},
              {"id": 2, "customer": {"name": "Bob", "city": "Turku"}, "tags": [], "total": 3, "paid": false}
            ]
            """);
        var ws = await fx.GetAsync();

        var table = await ws.ImportAsync("orders", file, FileFormat.Json, false, Ct);

        Assert.Equal(2, table.RowCount);
        Assert.Equal(["id", "customer", "tags", "total", "paid"], table.Columns.Select(c => c.Name));
        Assert.Equal(["BIGINT", "STRUCT(\"NAME\" VARCHAR, CITY VARCHAR)", "VARCHAR[]", "DOUBLE", "BOOLEAN"], table.Columns.Select(c => c.Type));
        Assert.Equal("Turku", (await ws.ScalarAsync("SELECT customer.city FROM orders WHERE id = 2"))!.GetValue<string>());
        Assert.Equal(2, (await ws.ScalarAsync("SELECT len(tags) FROM orders WHERE id = 1"))!.GetValue<long>());
    }

    [Fact]
    public async Task One_object_or_several_objects_are_rows()
    {
        await using var fx = new WorkspaceFixture();
        var one = await WriteAsync(fx, "one.json", """{"a": 1, "b": "x"}""");
        var several = await WriteAsync(fx, "several.json", "{\"a\": 1}\n{\n  \"a\": 2\n}\n");
        var ws = await fx.GetAsync();

        var table = await ws.ImportAsync("one", one, FileFormat.Json, false, Ct);
        Assert.Equal(1, table.RowCount);
        Assert.Equal(["a", "b"], table.Columns.Select(c => c.Name));

        Assert.Equal(2, (await ws.ImportAsync("several", several, FileFormat.Json, false, Ct)).RowCount);
    }

    [Fact]
    public async Task Ndjson_is_one_object_per_line_with_a_byte_order_mark_and_blank_lines()
    {
        await using var fx = new WorkspaceFixture();
        var file = fx.Resolve("events.ndjson");
        await File.WriteAllTextAsync(file.FullPath, "{\"id\":1,\"kind\":\"open\"}\n\n{\"id\":2,\"kind\":\"close\",\"extra\":{\"n\":[1,2]}}\n", new UTF8Encoding(true), Ct);
        var ws = await fx.GetAsync();

        var table = await ws.ImportAsync("events", file, FileFormat.Ndjson, false, Ct);

        Assert.Equal(2, table.RowCount);
        Assert.Equal(["id", "kind", "extra"], table.Columns.Select(c => c.Name));
        Assert.Equal("STRUCT(N BIGINT[])", table.Columns[2].Type);
    }

    [Fact]
    public async Task A_value_that_changes_type_late_in_the_file_widens_the_column_instead_of_failing()
    {
        await using var fx = new WorkspaceFixture();
        var builder = new StringBuilder();
        for (var i = 0; i < 30_000; i++)
        {
            builder.Append("{\"v\":").Append(i).Append("}\n");
        }

        builder.Append("{\"v\":\"text\"}\n");
        var file = await WriteAsync(fx, "late.ndjson", builder.ToString());
        var ws = await fx.GetAsync();

        var table = await ws.ImportAsync("late", file, FileFormat.Ndjson, false, Ct);

        Assert.Equal(30_001, table.RowCount);
        Assert.Equal("JSON", Assert.Single(table.Columns).Type);
    }

    [Theory]
    [InlineData("bad.json", FileFormat.Json, "{\"a\": 1,}", "not valid JSON")]
    [InlineData("bad.json", FileFormat.Json, "[{\"a\": 1}", "not valid JSON")]
    [InlineData("empty.json", FileFormat.Json, "  \n", "holds no JSON values")]
    [InlineData("scalar.json", FileFormat.Json, "42", "must hold an array of objects, or objects")]
    [InlineData("two.json", FileFormat.Json, "[{\"a\":1}] [{\"a\":2}]", "one array")]
    [InlineData("mixed.json", FileFormat.Json, "{\"a\":1} 2", "must hold an array of objects, or objects")]
    [InlineData("comment.json", FileFormat.Json, "// c\n{\"a\":1}", "not valid JSON")]
    [InlineData("array.ndjson", FileFormat.Ndjson, "[{\"a\":1}]", "Every line of an NDJSON file must be a JSON object")]
    [InlineData("empty.ndjson", FileFormat.Ndjson, "", "holds no NDJSON values")]
    public async Task Invalid_or_misshapen_files_are_USAGE(string name, FileFormat format, string content, string expected)
    {
        await using var fx = new WorkspaceFixture();
        var file = await WriteAsync(fx, name, content);
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", file, format, false, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fx.FolderPath, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Json_nested_too_deep_is_refused()
    {
        await using var fx = new WorkspaceFixture();
        var deep = "[" + string.Concat(Enumerable.Repeat("{\"a\":", 64)) + "1" + new string('}', 64) + "]";
        var file = await WriteAsync(fx, "deep.json", deep);
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", file, FileFormat.Json, false, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("deeper than an import accepts (64 levels)", ex.Message, StringComparison.Ordinal);

        // 64 levels in all (the array and 63 objects) are accepted.
        var ok = "[" + string.Concat(Enumerable.Repeat("{\"a\":", 63)) + "1" + new string('}', 63) + "]";
        await File.WriteAllTextAsync(file.FullPath, ok, Ct);
        Assert.Equal(1, (await ws.ImportAsync("t", file, FileFormat.Json, false, Ct)).RowCount);
    }

    [Fact]
    public async Task Rows_and_files_larger_than_the_caps_are_refused()
    {
        var limits = new JsonFileLimits { MaxObjectBytes = 1000, MaxFileBytes = 100_000 };
        await using var fx = new WorkspaceFixture(settings: new WorkspaceEngineSettings { FileLimits = new FileImportLimits { Json = limits } });
        var ws = await fx.GetAsync();

        var row = await WriteAsync(fx, "row.json", "[{\"a\":1},{\"a\":\"" + new string('x', 2000) + "\"}]");
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", row, FileFormat.Json, false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("larger than an import accepts", ex.Message, StringComparison.Ordinal);

        // One row of many small tokens, none of them large on its own.
        var wide = await WriteAsync(fx, "wide.ndjson", "{" + string.Join(",", Enumerable.Range(0, 300).Select(i => $"\"k{i}\":{i}")) + "}\n");
        ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", wide, FileFormat.Ndjson, false, Ct));
        Assert.Contains("larger than an import accepts", ex.Message, StringComparison.Ordinal);

        var big = await WriteAsync(fx, "big.ndjson", string.Concat(Enumerable.Repeat("{\"a\":1}\n", 20_000)));
        ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", big, FileFormat.Ndjson, false, Ct));
        Assert.Contains("larger than a JSON import may be", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Theory]
    [InlineData(FileFormat.Json, "out.json")]
    [InlineData(FileFormat.Ndjson, "out.ndjson")]
    public async Task Export_then_import_round_trips(FileFormat format, string fileName)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("""
            CREATE TABLE src AS
            SELECT range AS id, 'name ' || range AS name, (range * 1.25)::DECIMAL(12,2) AS amount,
                   TIMESTAMP '2024-01-02 03:04:05' + to_days(range::INTEGER) AS ts, range % 2 = 0 AS even,
                   {'k': range, 'tags': ['x', 'y']} AS nested
            FROM range(1000)
            """);
        var target = fx.Resolve(fileName);

        var export = await ws.ExportAsync("SELECT * FROM src WHERE id >= ? ORDER BY id", [500L], target, format, Ct);

        Assert.Equal(500, export.RowCount);
        Assert.Equal(format, export.Format);
        Assert.Equal([target.FullPath], Directory.GetFiles(fx.FolderPath));
        var text = await File.ReadAllTextAsync(target.FullPath, Ct);
        if (format == FileFormat.Json)
        {
            Assert.StartsWith("[", text.TrimStart(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(500, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.All(text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => Assert.StartsWith("{", line, StringComparison.Ordinal));
        }

        var imported = await ws.ImportAsync("back", target, format, false, Ct);
        Assert.Equal(500, imported.RowCount);
        Assert.Equal(["id", "name", "amount", "ts", "even", "nested"], imported.Columns.Select(c => c.Name));
        var diff = await ws.QueryAsync("""
            SELECT count(*) AS n FROM (
              SELECT id, name, amount, ts, even, nested.k AS k, nested.tags AS tags FROM src WHERE id >= 500
              EXCEPT
              SELECT id::BIGINT, name, amount::DECIMAL(12,2), ts::TIMESTAMP, even, nested.k::BIGINT, nested.tags::VARCHAR[] FROM back)
            """);
        Assert.Equal(0, diff.Rows[0]["n"]!.GetValue<long>());
    }

    [Fact]
    public async Task Excel_export_is_USAGE_and_writes_nothing()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync("SELECT 1 AS x", [], fx.Resolve("out.xlsx"), FileFormat.Xlsx, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("Export to Excel is not available", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(fx.FolderPath));
    }

    [Fact]
    public async Task Agent_sql_still_cannot_read_json_files_after_a_json_import()
    {
        await using var fx = new WorkspaceFixture();
        var file = await WriteAsync(fx, "in.json", "[{\"a\":1}]");
        var other = await WriteAsync(fx, "other.json", "[{\"b\":2}]");
        var outside = Path.Combine(fx.OutsidePath, "outside.json");
        await File.WriteAllTextAsync(outside, "[{\"c\":3}]", Ct);
        var ws = await fx.GetAsync();

        await ws.ImportAsync("t", file, FileFormat.Json, false, Ct);

        foreach (var path in new[] { file.FullPath, other.FullPath, outside })
        {
            var literal = path.Replace("'", "''", StringComparison.Ordinal);
            var ex = await ws.FailsAsync($"SELECT * FROM read_json('{literal}')", ErrorCode.QueryError);
            // The agent wrote the path itself, so the message may repeat it (on Windows the
            // temp folder is under the user profile and comes out redacted; on Linux it does not).
            Assert.Contains("Cannot access", ex.Message, StringComparison.Ordinal);
            await ws.FailsAsync($"SELECT * FROM read_ndjson_objects('{literal}')", ErrorCode.QueryError);
        }

        Assert.Equal(1, (await ws.ScalarAsync("SELECT a FROM t"))!.GetValue<long>());
    }
}
