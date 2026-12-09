using LocalMcp.Core.Contracts;
using LocalMcp.Core.Tests.Data;
using LocalMcp.Core.Workspace;
using LocalMcp.Core.Workspace.Loading;

namespace LocalMcp.Core.Tests.Workspace.Loading;

/// <summary>WP 2C: SQLite sources through the real query pipeline into the real workspace.</summary>
public sealed class WorkspaceLoaderTests
{
    private const string Typed = """
        CREATE TABLE m (
          id INTEGER PRIMARY KEY, amount DECIMAL(18,4), price NUMERIC, created DATETIME, at_tz TIMESTAMPTZ,
          day DATE, flag BOOLEAN, name TEXT, data BLOB, ratio REAL, doc JSON, code UUID);
        INSERT INTO m VALUES
          (1, '12345.6789', 1.5, '2024-01-02 03:04:05.123456', '2024-01-02T03:04:05.5+02:00', '2024-02-29', 1, 'x', X'0102', 0.1, '{"a":[1,2]}', NULL),
          (2, '-0.0001', 3, '1999-12-31 23:59:59', '2024-06-01T00:00:00Z', '1970-01-01', 0, 'ünïcode', NULL, -2.5, 'null', NULL),
          (3, '99999999.9999', NULL, '2024-03-10T12:00', '2024-03-10T12:00:00-05:00', NULL, NULL, NULL, NULL, NULL, NULL, NULL),
          (4, NULL, -7, NULL, NULL, NULL, NULL, '', X'', 1e300, '[]', NULL);
        """;

    private const string TenRows = """
        CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10)
        INSERT INTO t SELECT i, printf('%0100d', i) FROM n;
        """;

    private static CancellationToken Ct => WorkspaceFixture.Ct;

    private static WorkspaceLoader Loader(RunnerFixture runner) => new(runner.Runner, runner.Profiles, TimeProvider.System);

    [Fact]
    public async Task Decimal_and_timestamp_values_survive_unchanged()
    {
        using var db = new TempSqliteDatabase(Typed);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var result = await Loader(runner).LoadAsync(ws, new LoadRequest("local", "SELECT * FROM m ORDER BY id", [], "m"), Ct);

        Assert.False(result.Truncated);
        Assert.Equal(4, result.Table.RowCount);
        var types = result.Table.Columns.ToDictionary(c => c.Name, c => c.Type);
        Assert.Equal("BIGINT", types["id"]);
        Assert.Equal("DECIMAL(18,4)", types["amount"]);
        Assert.Equal("DOUBLE", types["price"]);
        Assert.Equal("TIMESTAMP", types["created"]);
        Assert.Equal("TIMESTAMP WITH TIME ZONE", types["at_tz"]);
        Assert.Equal("DATE", types["day"]);
        Assert.Equal("BOOLEAN", types["flag"]);
        Assert.Equal("VARCHAR", types["name"]);
        Assert.Equal("BLOB", types["data"]);
        Assert.Equal("DOUBLE", types["ratio"]);
        Assert.Equal("JSON", types["doc"]);
        Assert.Equal("UUID", types["code"]);

        // The same values as db_query returns from the source, column by column.
        var source = (await runner.QueryAsync("SELECT * FROM m ORDER BY id")).Rows;
        var loaded = (await ws.QueryAsync("SELECT * FROM m ORDER BY id")).Rows;
        Assert.Equal(source.Count, loaded.Count);
        for (var i = 0; i < source.Count; i++)
        {
            foreach (var column in new[] { "id", "amount", "created", "day", "flag", "name", "data", "ratio" })
            {
                Assert.True(
                    Equivalent(source[i][column]?.ToJsonString(), loaded[i][column]?.ToJsonString()),
                    $"row {i + 1} {column}: {source[i][column]?.ToJsonString()} vs {loaded[i][column]?.ToJsonString()}");
            }

            // TIMESTAMPTZ keeps the instant; DuckDB returns it in UTC.
            var sourceTz = source[i]["at_tz"]?.GetValue<string>();
            var loadedTz = loaded[i]["at_tz"]?.GetValue<string>();
            Assert.Equal(Instant(sourceTz), Instant(loadedTz));
        }

        Assert.Equal("12345.6789", loaded[0]["amount"]!.GetValue<string>());
        Assert.Equal("-0.0001", loaded[1]["amount"]!.GetValue<string>());
        Assert.Equal("99999999.9999", loaded[2]["amount"]!.GetValue<string>());
        Assert.Equal("2024-01-02T03:04:05.123456", loaded[0]["created"]!.GetValue<string>());
        Assert.Equal("2024-01-02T01:04:05.5Z", loaded[0]["at_tz"]!.GetValue<string>());
        Assert.Equal("2024-03-10T17:00:00Z", loaded[2]["at_tz"]!.GetValue<string>());

        // JSON keeps JSON, including a JSON null, and SQL NULL stays NULL.
        Assert.Equal("{\"a\":[1,2]}", loaded[0]["doc"]!.GetValue<string>());
        Assert.Equal("null", loaded[1]["doc"]!.GetValue<string>());
        Assert.Null(loaded[2]["doc"]);
        Assert.Equal("1", (await ws.ScalarAsync("SELECT doc->>'$.a[0]' FROM m WHERE id = 1"))!.GetValue<string>());

        // DECIMAL is a real DECIMAL in the workspace: exact arithmetic.
        Assert.Equal("100012345.6787", (await ws.ScalarAsync("SELECT sum(amount) FROM m"))!.GetValue<string>());
    }

    [Fact]
    public async Task Parameters_and_replace_work()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var loader = Loader(runner);

        await loader.LoadAsync(ws, new LoadRequest("local", "SELECT id FROM t WHERE id > ?", [7L], "t"), Ct);
        Assert.Equal(3, (await ws.ScalarAsync("SELECT count(*) FROM t"))!.GetValue<long>());

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => loader.LoadAsync(ws, new LoadRequest("local", "SELECT id FROM t", [], "T"), Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(3, (await ws.ScalarAsync("SELECT count(*) FROM t"))!.GetValue<long>());

        var replaced = await loader.LoadAsync(ws, new LoadRequest("local", "SELECT id, name FROM t", [], "t", Replace: true), Ct);
        Assert.Equal(10, replaced.Table.RowCount);
        Assert.Single(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Rows_limit_truncates_and_keeps_the_rows_so_far()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var loader = Loader(runner);

        var result = await loader.LoadAsync(ws, new LoadRequest("local", "SELECT * FROM t ORDER BY id", [], "five", Limits: new RequestedLoadLimits(MaxRows: 5)), Ct);
        Assert.True(result.Truncated);
        Assert.Equal(5, result.Table.RowCount);
        Assert.Equal(15, (await ws.ScalarAsync("SELECT sum(id) FROM five"))!.GetValue<long>());

        result = await loader.LoadAsync(ws, new LoadRequest("local", "SELECT * FROM t", [], "ten", Limits: new RequestedLoadLimits(MaxRows: 10)), Ct);
        Assert.False(result.Truncated);
        Assert.Equal(10, result.Table.RowCount);
    }

    [Fact]
    public async Task Bytes_limit_truncates_and_keeps_the_rows_so_far()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        // Each row is 8 (id) + 100 (name) bytes.
        var result = await Loader(runner).LoadAsync(ws, new LoadRequest("local", "SELECT id, name FROM t ORDER BY id", [], "t", Limits: new RequestedLoadLimits(MaxBytes: 350)), Ct);
        Assert.True(result.Truncated);
        Assert.Equal(3, result.Table.RowCount);
    }

    [Fact]
    public async Task The_profile_load_ceiling_cannot_be_raised()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await runner.Profiles.SaveAsync(runner.Profile with { LoadCeiling = new LoadLimits(4, 1_000_000, TimeSpan.FromMinutes(1)) }, Ct);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var result = await Loader(runner).LoadAsync(ws, new LoadRequest("local", "SELECT * FROM t", [], "t", Limits: new RequestedLoadLimits(MaxRows: 1000)), Ct);
        Assert.True(result.Truncated);
        Assert.Equal(4, result.Table.RowCount);
    }

    [Fact]
    public async Task Timeout_stops_the_load_and_drops_the_table()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Loader(runner).LoadAsync(
            ws,
            new LoadRequest("local", "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT i FROM n", [], "endless", Limits: new RequestedLoadLimits(Timeout: TimeSpan.FromMilliseconds(300))),
            Ct));
        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Pause_stops_the_load()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var loading = Loader(runner).LoadAsync(
            ws,
            new LoadRequest("local", "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT i FROM n", [], "endless"),
            Ct);
        await Task.Delay(300, Ct);
        runner.Pause.Pause();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => loading);
        Assert.Equal(ErrorCode.Paused, ex.Code);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Workspace_size_cap_is_LIMIT_EXCEEDED()
    {
        using var db = new TempSqliteDatabase();
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture(
            new WorkspaceOptions { MaxBytesPerWorkspace = 2L * 1024 * 1024 },
            WorkspaceEngineSettings.Default with { SizeCheckRows = 512 });
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Loader(runner).LoadAsync(
            ws,
            new LoadRequest("local", "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 500000) SELECT i, hex(randomblob(64)) AS s FROM n", [], "big"),
            Ct));
        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task A_load_larger_than_the_memory_limit_completes()
    {
        const int rows = 600_000;
        using var db = new TempSqliteDatabase($"""
            CREATE TABLE big (id INTEGER PRIMARY KEY, payload TEXT, amount DECIMAL(12,2));
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {rows})
            INSERT INTO big SELECT i, hex(randomblob(100)), i / 100.0 FROM n;
            """);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture(settings: WorkspaceEngineSettings.Default with { MemoryLimit = "32MB", Threads = 1 });
        var ws = await fx.GetAsync();
        Assert.Equal("30.5 MiB", (await ws.ScalarAsync("SELECT current_setting('memory_limit')"))!.GetValue<string>());

        var result = await Loader(runner).LoadAsync(ws, new LoadRequest("local", "SELECT * FROM big", [], "big"), Ct);

        Assert.False(result.Truncated);
        Assert.Equal(rows, result.Table.RowCount);
        Assert.True(ws.SizeBytes > 48L * 1024 * 1024, $"workspace is only {ws.SizeBytes} bytes, not well above the 32 MB memory limit");
        var check = (await ws.QueryAsync("SELECT sum(id) AS ids, sum(amount) AS total, min(length(payload)) AS len FROM big")).Rows[0];
        Assert.Equal((long)rows * (rows + 1) / 2, check["ids"]!.GetValue<long>());
        var cents = (long)rows * (rows + 1) / 2;
        Assert.Equal(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{cents / 100}.{cents % 100:00}"), check["total"]!.GetValue<string>());
        Assert.Equal(200, check["len"]!.GetValue<long>());
    }

    [Fact]
    public async Task Unknown_profile_and_bad_table_name_fail_before_any_work()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db, enabled: false);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var loader = Loader(runner);

        Assert.Equal(ErrorCode.UnknownProfile, (await Assert.ThrowsAsync<LocalMcpException>(() => loader.LoadAsync(ws, new LoadRequest("local", "SELECT 1", [], "t"), Ct))).Code);
        Assert.Equal(ErrorCode.UnknownProfile, (await Assert.ThrowsAsync<LocalMcpException>(() => loader.LoadAsync(ws, new LoadRequest("nope", "SELECT 1", [], "t"), Ct))).Code);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => loader.LoadAsync(ws, new LoadRequest("local", "SELECT 1", [], "bad name"), Ct))).Code);
    }

    [Fact]
    public async Task Duplicate_and_empty_source_column_names_are_made_unique()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var result = await Loader(runner).LoadAsync(ws, new LoadRequest("local", "SELECT 1 AS a, 2 AS A, 3 AS \"\"", [], "t"), Ct);
        Assert.Equal(["a", "A_2", "column_3"], result.Table.Columns.Select(c => c.Name));
        Assert.Equal(["BIGINT", "BIGINT", "BIGINT"], result.Table.Columns.Select(c => c.Type));
    }

    [Fact]
    public async Task A_value_that_does_not_fit_the_column_fails_clearly()
    {
        // SQLite's dynamic typing: an INTEGER column can hold text.
        using var db = new TempSqliteDatabase("CREATE TABLE d (n INTEGER); INSERT INTO d VALUES (1), ('abc');");
        using var runner = new RunnerFixture(db);
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Loader(runner).LoadAsync(ws, new LoadRequest("local", "SELECT n FROM d", [], "d"), Ct));
        Assert.Equal(ErrorCode.QueryError, ex.Code);
        Assert.Contains("'n'", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    private static DateTimeOffset? Instant(string? text) =>
        text is null ? null : DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    private static bool Equivalent(string? a, string? b)
    {
        if (a == b)
        {
            return true;
        }

        // Numbers: the source maps SQLite DECIMAL to a string, DuckDB DOUBLE to a number.
        return a is not null && b is not null
            && decimal.TryParse(a.Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x)
            && decimal.TryParse(b.Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)
            && x == y;
    }
}
