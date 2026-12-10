using LocalMcp.Core.Contracts;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Tests.Data;
using LocalMcp.Core.Workspace;
using LocalMcp.Core.Workspace.Loading;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>
/// WP 6B: the workspace knows which profiles each table's rows came from, and saved workspaces
/// keep it (load, save, rename, list, restart, open), so remote clients can be given only those
/// whose sources are on their allowlist.
/// </summary>
public sealed class SavedWorkspaceSourceTests
{
    private static readonly SourceProfile Sales = new(Guid.Parse("00000000-0000-4000-8000-00000000000a"), "sales");
    private static readonly SourceProfile Payroll = new(Guid.Parse("00000000-0000-4000-8000-00000000000b"), "payroll");

    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static SavedWorkspaceLocation Named(string name) => SavedWorkspaceLocation.Saved(name);

    /// <summary>A table as workspace_load creates it: rows streamed in, from <paramref name="source"/>.</summary>
    private static async Task LoadAsync(IWorkspace ws, string table, SourceProfile source, int rows = 3)
    {
        var writer = await ws.CreateTableAsync(table, [new WorkspaceColumn("id", "BIGINT"), new WorkspaceColumn("v", "VARCHAR")], true, source, Ct);
        await using (writer)
        {
            for (var i = 0; i < rows; i++)
            {
                writer.AppendRow([(long)i, source.Name]);
            }

            await writer.CompleteAsync(Ct);
        }
    }

    private static async Task<Dictionary<string, TableSource>> SourcesAsync(IWorkspace ws) =>
        (await ((DuckDbWorkspace)ws).ListSourcesAsync(Ct)).ToDictionary(s => s.Table, StringComparer.OrdinalIgnoreCase);

    private static string[] Names(TableSource source) => source.Profiles.Select(p => p.Name).ToArray();

    [Fact]
    public async Task A_load_through_the_loader_records_its_profile()
    {
        using var db = new TempSqliteDatabase("CREATE TABLE t (id INTEGER, name TEXT); INSERT INTO t VALUES (1, 'a');");
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        await new WorkspaceLoader(runner.Runner, runner.Profiles, TimeProvider.System).LoadAsync(ws, new LoadRequest("local", "SELECT * FROM t", [], "orders"), Ct);

        var source = (await SourcesAsync(ws))["orders"];
        Assert.Equal([new SourceProfile(runner.Profile.Id, "local")], source.Profiles);
        Assert.False(source.UnknownOrigin);
    }

    [Fact]
    public async Task Sources_survive_save_rename_list_restart_and_open()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        await LoadAsync(ws, "salaries", Payroll);
        await ws.QueryAsync("CREATE SCHEMA stats");
        await ws.QueryAsync("CREATE TABLE stats.daily AS SELECT 1 AS n");

        await fx.Manager.SaveAsync("s1", Named("monthly"), false, Ct);
        await fx.Manager.Saved.RenameAsync("monthly", "Quarterly", Ct);

        // A new manager on the same folders: the app after a restart.
        await using var restarted = new WorkspaceManager(fx.Paths, fx.Settings, WorkspaceEngineSettings.Default, new SqlPreparer(), fx.Pause, TimeProvider.System);
        var listed = Assert.Single(await restarted.Saved.ListAsync(Ct));
        Assert.Equal("Quarterly", listed.Name);
        Assert.Equal(["sales"], Names(listed.SourceOf("orders")));
        Assert.Equal(["payroll"], Names(listed.SourceOf("salaries")));
        Assert.True(listed.SourceOf("stats.daily").UnknownOrigin);
        Assert.False(listed.SourceOf("orders").UnknownOrigin);
        Assert.Equal([Payroll, Sales], listed.SourceProfiles);
        Assert.True(listed.HasUnknownOrigin);

        // Opened in another session, the tables keep their sources, and a new save keeps them.
        await restarted.OpenAsync("s2", Named("quarterly"), false, Ct);
        var opened = await SourcesAsync(await restarted.GetAsync("s2", Ct));
        Assert.Equal(["sales"], Names(opened["orders"]));
        Assert.False(opened["orders"].UnknownOrigin);
        Assert.True(opened["stats.daily"].UnknownOrigin);
        await (await restarted.GetAsync("s2", Ct)).QueryAsync("DROP TABLE stats.daily");
        await restarted.SaveAsync("s2", Named("copy"), false, Ct);
        var copy = (await restarted.Saved.ListAsync(Ct)).Single(s => s.Name == "copy");
        Assert.False(copy.HasUnknownOrigin);
        Assert.Equal([Payroll, Sales], copy.SourceProfiles);
    }

    [Fact]
    public async Task Imported_files_and_opened_files_are_of_unknown_origin()
    {
        await using var fx = new WorkspaceFixture();
        await File.WriteAllTextAsync(Path.Combine(fx.FolderPath, "in.csv"), "a,b\n1,2\n", Ct);
        DuckDbTestFiles.Create(Path.Combine(fx.FolderPath, "given.duckdb"), "CREATE TABLE given AS SELECT 1 AS v");
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);

        await ws.ImportAsync("csv", fx.Resolve("in.csv"), FileFormat.Csv, false, Ct);
        await fx.Manager.OpenAsync("s1", SavedWorkspaceLocation.InFile(fx.Resolve("given.duckdb")), false, Ct);

        var sources = await SourcesAsync(ws);
        Assert.True(sources["csv"].UnknownOrigin);
        Assert.Empty(sources["csv"].Profiles);
        Assert.True(sources["given"].UnknownOrigin);
        Assert.False(sources["orders"].UnknownOrigin);

        // Replacing a loaded table with a file makes it unknown; loading over it again makes it known.
        await ws.ImportAsync("orders", fx.Resolve("in.csv"), FileFormat.Csv, true, Ct);
        Assert.True((await SourcesAsync(ws))["orders"].UnknownOrigin);
        await LoadAsync(ws, "orders", Payroll);
        Assert.Equal(["payroll"], Names((await SourcesAsync(ws))["orders"]));
        Assert.False((await SourcesAsync(ws))["orders"].UnknownOrigin);
    }

    [Fact]
    public async Task Excel_json_and_ndjson_imports_are_of_unknown_origin_also_over_a_loaded_table()
    {
        await using var fx = new WorkspaceFixture();
        await File.WriteAllTextAsync(Path.Combine(fx.FolderPath, "in.json"), "[{\"a\":1}]", Ct);
        await File.WriteAllTextAsync(Path.Combine(fx.FolderPath, "in.ndjson"), "{\"a\":1}\n", Ct);
        new XlsxBuilder().Sheet("S", ["a"], [1]).Save(Path.Combine(fx.FolderPath, "in.xlsx"));
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);

        await ws.ImportAsync("json", fx.Resolve("in.json"), FileFormat.Json, false, Ct);
        await ws.ImportAsync("ndjson", fx.Resolve("in.ndjson"), FileFormat.Ndjson, false, Ct);
        await ws.ImportAsync("orders", fx.Resolve("in.xlsx"), FileFormat.Xlsx, true, ImportOptions.Default, Ct);

        var sources = await SourcesAsync(ws);
        Assert.All(["json", "ndjson", "orders"], t => Assert.True(sources[t].UnknownOrigin, t));
        Assert.All(["json", "ndjson", "orders"], t => Assert.Empty(sources[t].Profiles));
    }

    [Fact]
    public async Task Reads_change_nothing_and_a_table_created_with_sql_is_of_unknown_origin()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        await LoadAsync(ws, "salaries", Payroll);

        await ws.QueryAsync("SELECT * FROM orders JOIN salaries USING (id)");
        await ws.QueryAsync("WITH x AS (SELECT * FROM salaries WHERE id > ?) SELECT * FROM orders, x", 0L);
        await ws.QueryAsync("FROM orders");
        await ws.QueryAsync("DESCRIBE orders");
        var sources = await SourcesAsync(ws);
        Assert.Equal(["sales"], Names(sources["orders"]));
        Assert.Equal(["payroll"], Names(sources["salaries"]));

        await ws.QueryAsync("CREATE TABLE summary AS SELECT count(*) AS n FROM orders");
        sources = await SourcesAsync(ws);
        Assert.True(sources["summary"].UnknownOrigin);

        // Its rows can only come from what the workspace held (or the statement's text).
        Assert.Equal(["payroll", "sales"], Names(sources["summary"]));

        // Dropping it leaves the loaded tables as they were: "created" is not data.
        await ws.QueryAsync("DROP TABLE summary");
        sources = await SourcesAsync(ws);
        Assert.False(sources["orders"].UnknownOrigin);
    }

    [Fact]
    public async Task Rows_moved_between_tables_take_their_sources_along_even_after_the_source_is_dropped()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        await LoadAsync(ws, "salaries", Payroll);

        await ws.QueryAsync("INSERT INTO orders SELECT * FROM salaries");
        await ws.QueryAsync("DROP TABLE salaries");
        await fx.Manager.SaveAsync("s1", Named("laundered"), false, Ct);

        var saved = Assert.Single(await fx.Manager.Saved.ListAsync(Ct));
        Assert.Equal(["orders"], saved.Tables);
        Assert.Equal([Payroll, Sales], saved.SourceProfiles);
        Assert.False(saved.HasUnknownOrigin);
    }

    [Fact]
    public async Task A_temporary_table_or_a_rename_does_not_hide_where_rows_came_from()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "salaries", Payroll);

        // Through a temporary table, then into a table loaded later from another profile.
        await ws.QueryAsync("CREATE TEMP TABLE hold AS SELECT * FROM salaries");
        await ws.QueryAsync("DROP TABLE salaries");
        await LoadAsync(ws, "orders", Sales);
        await ws.QueryAsync("INSERT INTO orders SELECT * FROM hold");
        Assert.Equal(["payroll", "sales"], Names((await SourcesAsync(ws))["orders"]));

        // A rename keeps the table's record (DuckDB keeps its oid).
        await LoadAsync(ws, "fresh", Sales);
        await ws.QueryAsync("ALTER TABLE fresh RENAME TO renamed");
        var renamed = (await SourcesAsync(ws))["renamed"];
        Assert.False(renamed.UnknownOrigin);

        // CREATE OR REPLACE makes a new table.
        await ws.QueryAsync("CREATE OR REPLACE TABLE renamed AS SELECT 1 AS id");
        Assert.True((await SourcesAsync(ws))["renamed"].UnknownOrigin);
    }

    [Fact]
    public async Task A_stale_damaged_or_missing_record_makes_every_table_of_unknown_origin()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        foreach (var name in new[] { "stale", "damaged", "missing" })
        {
            await fx.Manager.SaveAsync("s1", Named(name), false, Ct);
        }

        var dir = fx.Manager.Saved.Directory;
        Assert.All(await fx.Manager.Saved.ListAsync(Ct), s => Assert.False(s.HasUnknownOrigin));

        // The record of an older file put back next to a newer one of another size.
        var old = await File.ReadAllBytesAsync(Path.Combine(dir, "stale.sources.json"), Ct);
        await LoadAsync(ws, "more", Sales, rows: 50_000);
        await fx.Manager.SaveAsync("s1", Named("stale"), true, Ct);
        await File.WriteAllBytesAsync(Path.Combine(dir, "stale.sources.json"), old, Ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "damaged.sources.json"), "{ not json", Ct);
        File.Delete(Path.Combine(dir, "missing.sources.json"));

        var list = await fx.Manager.Saved.ListAsync(Ct);
        Assert.Equal(3, list.Count);
        Assert.All(list, s => Assert.True(s.HasUnknownOrigin));
        Assert.All(list, s => Assert.Empty(s.SourceProfiles));

        // Deleting removes the record with the file.
        await fx.Manager.Saved.DeleteAsync("damaged", Ct);
        Assert.False(File.Exists(Path.Combine(dir, "damaged.sources.json")));
    }

    [Fact]
    public async Task Overwriting_replaces_the_record_and_a_crash_leaves_none_rather_than_the_old_one()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        await fx.Manager.SaveAsync("s1", Named("one"), false, Ct);

        var other = await fx.GetAsync("s2");
        await LoadAsync(other, "orders", Payroll);
        await fx.Manager.SaveAsync("s2", Named("one"), true, Ct);

        Assert.Equal([Payroll], Assert.Single(await fx.Manager.Saved.ListAsync(Ct)).SourceProfiles);
    }

    [Fact]
    public async Task The_manager_checks_a_callers_filter_under_the_lock()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await LoadAsync(ws, "orders", Sales);
        await fx.Manager.SaveAsync("s1", Named("sales_only"), false, Ct);
        await LoadAsync(ws, "salaries", Payroll);
        await fx.Manager.SaveAsync("s1", Named("mixed"), false, Ct);
        bool OnlySales(SavedWorkspaceInfo info) => !info.HasUnknownOrigin && info.SourceProfiles.All(p => p.Id == Sales.Id);

        var opened = await fx.Manager.OpenAsync("s2", Named("sales_only"), false, OnlySales, Ct);
        Assert.Equal(["orders"], opened.Tables.Select(t => t.Name));

        var refused = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s3", Named("mixed"), false, OnlySales, Ct));
        var missing = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.OpenAsync("s3", Named("nosuch"), false, OnlySales, Ct));
        Assert.Equal(ErrorCode.Usage, refused.Code);
        Assert.Equal(missing.Message.Replace("nosuch", "mixed", StringComparison.Ordinal), refused.Message);
        Assert.Empty(await (await fx.GetAsync("s3")).ListTablesAsync(Ct));

        var replace = await Assert.ThrowsAsync<LocalMcpException>(() => fx.Manager.SaveAsync("s2", Named("mixed"), true, OnlySales, Ct));
        Assert.Equal(ErrorCode.NotAllowedForClient, replace.Code);
        Assert.Equal([Payroll, Sales], (await fx.Manager.Saved.ListAsync(Ct)).Single(s => s.Name == "mixed").SourceProfiles);
        await fx.Manager.SaveAsync("s2", Named("sales_only"), true, OnlySales, Ct);
    }

    [Theory]
    [InlineData("SELECT 1", "Read")]
    [InlineData("  -- note\n /* a /* nested */ comment */ select * from t", "Read")]
    [InlineData("FROM t", "Read")]
    [InlineData("VALUES (1)", "Read")]
    [InlineData("TABLE t", "Read")]
    [InlineData("DESCRIBE t", "Read")]
    [InlineData("SHOW TABLES", "Read")]
    [InlineData("SUMMARIZE t", "Read")]
    [InlineData("WITH x AS (SELECT ')' AS p, \"q\"\"(\" FROM t) SELECT * FROM x", "Read")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < $1), s AS MATERIALIZED (SELECT 2) FROM r", "Read")]
    [InlineData("WITH x AS NOT MATERIALIZED (SELECT 1) SELECT * FROM x", "Read")]
    [InlineData("WITH \"select\" AS (SELECT 1) SELECT * FROM \"select\"", "Read")]
    [InlineData("DROP TABLE t", "Define")]
    [InlineData("create schema s", "Define")]
    [InlineData("CREATE OR REPLACE TABLE x AS SELECT 1", "Define")]
    [InlineData("WITH values AS (SELECT 1 x) INSERT INTO a SELECT * FROM values", "Other")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO a SELECT * FROM x", "Other")]
    [InlineData("WITH x AS (SELECT E'\\')' ) INSERT INTO a VALUES (1)", "Other")]
    [InlineData("WITH x AS (SELECT $$)$$) INSERT INTO a VALUES (1)", "Other")]
    [InlineData("WITH x AS (SELECT 1", "Other")]
    [InlineData("(SELECT 1)", "Other")]
    [InlineData("INSERT INTO t VALUES (1)", "Other")]
    [InlineData("UPDATE t SET a = 1", "Other")]
    [InlineData("ALTER TABLE t RENAME TO u", "Other")]
    [InlineData("EXPLAIN ANALYZE INSERT INTO t VALUES (1)", "Other")]
    [InlineData("PIVOT t ON a", "Other")]
    [InlineData("", "Other")]
    [InlineData("/* unclosed SELECT", "Other")]
    public void Statements_are_classified_conservatively(string sql, string expected)
    {
        Assert.Equal(expected, StatementEffects.Classify(sql).ToString());
    }
}
