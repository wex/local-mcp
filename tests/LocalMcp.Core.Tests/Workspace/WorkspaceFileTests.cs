using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>ImportAsync / ExportAsync for CSV and Parquet with an already resolved path.</summary>
public sealed class WorkspaceFileTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private const string Sample = """
        SELECT range AS id, 'name ' || range AS name, (range * 1.25)::DECIMAL(12,2) AS amount,
               TIMESTAMPTZ '2024-01-02 03:04:05+00' + to_days(range::INTEGER) AS ts, range % 2 = 0 AS even
        FROM range(1000)
        """;

    [Theory]
    [InlineData(FileFormat.Csv, "out.csv")]
    [InlineData(FileFormat.Parquet, "out.parquet")]
    public async Task Export_then_import_round_trips(FileFormat format, string fileName)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE src AS " + Sample);

        var target = fx.Resolve(fileName);
        var export = await ws.ExportAsync("SELECT * FROM src WHERE id >= ? ORDER BY id", [500L], target, format, Ct);
        Assert.Equal(500, export.RowCount);
        Assert.Equal(format, export.Format);
        Assert.Equal("shared/" + fileName, export.Path);
        Assert.True(File.Exists(target.FullPath));
        Assert.Equal(new FileInfo(target.FullPath).Length, export.Bytes);

        // Nothing but the target is left in the folder (no temporary file).
        Assert.Equal([target.FullPath], Directory.GetFiles(fx.FolderPath));

        var imported = await ws.ImportAsync("back", target, format, replace: false, Ct);
        Assert.Equal("back", imported.Name);
        Assert.Equal(500, imported.RowCount);
        Assert.Equal(["id", "name", "amount", "ts", "even"], imported.Columns.Select(c => c.Name));

        var diff = await ws.QueryAsync("""
            SELECT count(*) AS n FROM (
              SELECT id, name, amount, ts, even FROM src WHERE id >= 500
              EXCEPT
              SELECT id::BIGINT, name, amount::DECIMAL(12,2), ts::TIMESTAMPTZ, even FROM back)
            """);
        Assert.Equal(0, diff.Rows[0]["n"]!.GetValue<long>());
    }

    [Fact]
    public async Task Parquet_keeps_types()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var target = fx.Resolve("typed.parquet");
        await ws.ExportAsync(Sample, [], target, FileFormat.Parquet, Ct);
        var table = await ws.ImportAsync("typed", target, FileFormat.Parquet, false, Ct);
        Assert.Equal(["BIGINT", "VARCHAR", "DECIMAL(12,2)", "TIMESTAMP WITH TIME ZONE", "BOOLEAN"], table.Columns.Select(c => c.Type));
    }

    [Fact]
    public async Task Import_of_an_existing_name_needs_replace()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var csv = fx.Resolve("in.csv");
        await File.WriteAllTextAsync(csv.FullPath, "a,b\n1,x\n2,y\n", Ct);
        await ws.QueryAsync("CREATE TABLE Data AS SELECT 42 AS old");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("data", csv, FileFormat.Csv, false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(42, (await ws.ScalarAsync("SELECT old FROM Data"))!.GetValue<long>());

        var table = await ws.ImportAsync("data", csv, FileFormat.Csv, true, Ct);
        Assert.Equal(2, table.RowCount);
        Assert.Equal(["a", "b"], table.Columns.Select(c => c.Name));
        Assert.Single(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task A_failed_import_keeps_the_old_table()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var bad = fx.Resolve("bad.parquet");
        await File.WriteAllTextAsync(bad.FullPath, "this is not parquet", Ct);
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS x");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync("t", bad, FileFormat.Parquet, true, Ct));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
        var table = Assert.Single(await ws.ListTablesAsync(Ct));
        Assert.Equal(["x"], table.Columns.Select(c => c.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]
    [InlineData("a-b")]
    [InlineData("a b")]
    [InlineData("x\"; DROP TABLE y; --")]
    public async Task Invalid_table_names_are_USAGE(string name)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var csv = fx.Resolve("in.csv");
        await File.WriteAllTextAsync(csv.FullPath, "a\n1\n", Ct);

        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => ws.ImportAsync(name, csv, FileFormat.Csv, false, Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => ws.CreateTableAsync(name, [new WorkspaceColumn("a", "INTEGER")], false, Ct))).Code);
    }

    [Fact]
    public async Task Export_overwrites_through_a_temporary_file()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var target = fx.Resolve("out.csv", overwrite: true);
        await File.WriteAllTextAsync(target.FullPath, "old content", Ct);

        await ws.ExportAsync("SELECT 1 AS x", [], target, FileFormat.Csv, Ct);
        Assert.Equal("x\n1\n", (await File.ReadAllTextAsync(target.FullPath, Ct)).ReplaceLineEndings("\n"));
        Assert.Single(Directory.GetFiles(fx.FolderPath));
    }

    [Fact]
    public async Task Export_does_not_replace_a_file_that_appeared_after_the_path_was_resolved()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var target = fx.Resolve("out.csv");
        await File.WriteAllTextAsync(target.FullPath, "someone else's", Ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync("SELECT 1 AS x", [], target, FileFormat.Csv, Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal("someone else's", await File.ReadAllTextAsync(target.FullPath, Ct));
        Assert.Single(Directory.GetFiles(fx.FolderPath));
    }

    [Fact]
    public async Task A_failed_export_leaves_no_file_and_no_staging_table()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var target = fx.Resolve("out.csv");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync("SELECT * FROM missing", [], target, FileFormat.Csv, Ct));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
        ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync("DROP TABLE x", [], target, FileFormat.Csv, Ct));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
        ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.ExportAsync("SELECT 1; SELECT 2", [], target, FileFormat.Csv, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);

        Assert.Empty(Directory.GetFiles(fx.FolderPath));
        Assert.Empty(await ws.ListTablesAsync(Ct));
        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
    }

    [Fact]
    public async Task Temp_tables_do_not_survive_an_import()
    {
        // Documented behaviour: file access reopens the database, so session-local objects go.
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TEMP TABLE scratch AS SELECT 1 AS x");
        var csv = fx.Resolve("in.csv");
        await File.WriteAllTextAsync(csv.FullPath, "a\n1\n", Ct);
        await ws.ImportAsync("t", csv, FileFormat.Csv, false, Ct);
        await ws.FailsAsync("SELECT * FROM scratch", ErrorCode.QueryError);
        Assert.Equal(1, (await ws.ScalarAsync("SELECT count(*) FROM t"))!.GetValue<long>());
    }
}
