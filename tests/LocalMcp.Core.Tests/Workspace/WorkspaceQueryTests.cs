using System.Diagnostics;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>IWorkspace.QueryAsync: SPEC 6 shape, statements, parameters, limits, timeout, cancellation, pause.</summary>
public sealed class WorkspaceQueryTests
{
    private const string Endless = "SELECT count(*) FROM range(1000000000000) a";

    private static CancellationToken Ct => WorkspaceFixture.Ct;

    [Fact]
    public async Task Agent_sql_creates_changes_and_drops_tables()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        await ws.QueryAsync("CREATE TABLE orders AS SELECT range AS id, range * 1.5 AS total FROM range(10)");
        await ws.QueryAsync("ALTER TABLE orders ADD COLUMN note VARCHAR");
        await ws.QueryAsync("UPDATE orders SET note = 'big' WHERE total > 10");
        await ws.QueryAsync("DELETE FROM orders WHERE id = 0");
        var result = await ws.QueryAsync("SELECT count(*) AS n, count(note) AS notes FROM orders");
        Assert.Equal(9, result.Rows[0]["n"]!.GetValue<long>());
        Assert.Equal(3, result.Rows[0]["notes"]!.GetValue<long>());

        var tables = await ws.ListTablesAsync(Ct);
        var orders = Assert.Single(tables);
        Assert.Equal("orders", orders.Name);
        Assert.Equal(9, orders.RowCount);
        Assert.Equal(["id", "total", "note"], orders.Columns.Select(c => c.Name));
        Assert.Equal(["BIGINT", "DECIMAL(21,1)", "VARCHAR"], orders.Columns.Select(c => c.Type));

        await ws.QueryAsync("DROP TABLE orders");
        Assert.Empty(await ws.ListTablesAsync(Ct));
    }

    [Fact]
    public async Task Result_has_the_spec_shape_and_type_mapping()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();

        var result = await ws.QueryAsync("""
            SELECT 1::INTEGER AS i, 9007199254740993::BIGINT AS big, 12345678901234567890.123456789::DECIMAL(38,9) AS wide,
                   1.50::DECIMAL(10,2) AS dec, 'x' AS s, true AS b, NULL AS n, 'NaN'::DOUBLE AS nan,
                   TIMESTAMPTZ '2024-01-02 03:04:05.123456+02' AS tz, TIMESTAMP '2024-01-02 03:04:05' AS ts,
                   DATE '2024-01-02' AS d, TIME '10:11:12' AS t, INTERVAL '1 year 2 months 3 days 04:05:06.5' AS iv,
                   '00000000-0000-0000-0000-000000000001'::UUID AS u, '\x01\x02'::BLOB AS bl, [1, 2] AS l,
                   {'a': 1, 'b': 'x'} AS st, 99999999999999999999999999999999999.999::DECIMAL(38,3) AS huge,
                   'infinity'::TIMESTAMP AS inf, 170141183460469231731687303715884105727::HUGEINT AS hi
            """);

        Assert.Equal(1, result.RowCount);
        Assert.False(result.Truncated);
        var types = result.Columns.ToDictionary(c => c.Name, c => c.Type);
        Assert.Equal("INTEGER", types["i"]);
        Assert.Equal("DECIMAL(38,9)", types["wide"]);
        Assert.Equal("DECIMAL(10,2)", types["dec"]);
        Assert.Equal("TIMESTAMP WITH TIME ZONE", types["tz"]);
        Assert.Equal("TIMESTAMP", types["ts"]);
        Assert.Equal("INTERVAL", types["iv"]);
        Assert.Equal("UUID", types["u"]);
        Assert.Equal("LIST", types["l"]);

        var row = result.Rows[0];
        Assert.Equal(1, row["i"]!.GetValue<long>());
        Assert.Equal("9007199254740993", row["big"]!.GetValue<string>());
        Assert.Equal("12345678901234567890.123456789", row["wide"]!.GetValue<string>());
        Assert.Equal("1.50", row["dec"]!.GetValue<string>());
        Assert.Equal("x", row["s"]!.GetValue<string>());
        Assert.True(row["b"]!.GetValue<bool>());
        Assert.Null(row["n"]);
        Assert.Equal("NaN", row["nan"]!.GetValue<string>());
        Assert.Equal("2024-01-02T01:04:05.123456Z", row["tz"]!.GetValue<string>());
        Assert.Equal("2024-01-02T03:04:05", row["ts"]!.GetValue<string>());
        Assert.Equal("2024-01-02", row["d"]!.GetValue<string>());
        Assert.Equal("10:11:12", row["t"]!.GetValue<string>());
        Assert.Equal("P1Y2M3DT4H5M6.5S", row["iv"]!.GetValue<string>());
        Assert.Equal("00000000-0000-0000-0000-000000000001", row["u"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String([1, 2]), row["bl"]!.GetValue<string>());
        Assert.Equal("[1,2]", row["l"]!.ToJsonString());
        Assert.Equal("{\"a\":1,\"b\":\"x\"}", row["st"]!.ToJsonString());
        Assert.Equal("99999999999999999999999999999999999.999", row["huge"]!.GetValue<string>());
        Assert.Equal("infinity", row["inf"]!.GetValue<string>());
        Assert.Equal("170141183460469231731687303715884105727", row["hi"]!.GetValue<string>());
    }

    [Fact]
    public async Task Duplicate_column_names_are_made_unique()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var result = await ws.QueryAsync("SELECT 1 AS a, 2 AS a");
        Assert.Equal(["a", "a_2"], result.Columns.Select(c => c.Name));
    }

    [Fact]
    public async Task Question_marks_are_bound_in_order()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var result = await ws.QueryAsync(
            "SELECT ?::BIGINT + ?::BIGINT AS sum, ? AS s, ?::DECIMAL(10,2) AS d, ? AS flag, ?::VARCHAR AS n, '?' AS literal",
            2L,
            3L,
            "text",
            1.25m,
            true,
            null);
        var row = result.Rows[0];
        Assert.Equal(5, row["sum"]!.GetValue<long>());
        Assert.Equal("text", row["s"]!.GetValue<string>());
        Assert.Equal("1.25", row["d"]!.GetValue<string>());
        Assert.True(row["flag"]!.GetValue<bool>());
        Assert.Null(row["n"]);
        Assert.Equal("?", row["literal"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("CREATE TABLE a (x INT); DROP TABLE a")]
    [InlineData("SELECT 1; /* comment */ DROP TABLE x")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-- only a comment")]
    public async Task Multiple_or_empty_statements_are_USAGE(string sql)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.FailsAsync(sql, ErrorCode.Usage);
    }

    [Theory]
    [InlineData("SELECT 1 AS x;")]
    [InlineData("SELECT ';' AS x")]
    [InlineData("SELECT $$a;b$$ AS x")]
    [InlineData("SELECT 1 /* nested /* comment; */ still */ AS x")]
    [InlineData("SELECT E'it\\'s;' AS x")]
    public async Task One_statement_with_semicolons_in_literals_runs(string sql)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var result = await ws.QueryAsync(sql);
        Assert.Single(result.Rows);
    }

    [Fact]
    public async Task Parameter_count_and_types_are_checked()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.QueryAsync("SELECT ?", [], null, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.QueryAsync("SELECT ?", [DateTime.Now], null, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public async Task Errors_are_QUERY_ERROR_with_DuckDB_message()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var ex = await ws.FailsAsync("SELECT * FROM missing_table", ErrorCode.QueryError);
        Assert.Contains("missing_table", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rows_are_truncated_by_the_lowered_row_limit()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var result = await ws.QueryAsync("SELECT range AS i FROM range(1000)", [], new RequestedLimits(MaxRows: 10), Ct);
        Assert.Equal(10, result.RowCount);
        Assert.True(result.Truncated);

        // The options are the ceiling: asking for more changes nothing.
        result = await ws.QueryAsync("SELECT range AS i FROM range(1000)", [], new RequestedLimits(MaxRows: 100_000), Ct);
        Assert.Equal(fx.Options.QueryLimits.MaxRows, result.RowCount);
        Assert.True(result.Truncated);

        result = await ws.QueryAsync("SELECT range AS i FROM range(10)", [], new RequestedLimits(MaxRows: 10), Ct);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Rows_are_truncated_by_bytes()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var result = await ws.QueryAsync("SELECT repeat('x', 100) AS s FROM range(100)", [], new RequestedLimits(MaxBytes: 1000), Ct);
        Assert.True(result.Truncated);
        Assert.InRange(result.RowCount, 1, 9);
        Assert.True(LocalMcp.Core.Data.ResultJson.SizeOf(result) <= 1000);
    }

    [Fact]
    public async Task Timeout_interrupts_the_statement()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            ws.QueryAsync(Endless, [], new RequestedLimits(Timeout: TimeSpan.FromMilliseconds(300)), Ct));
        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());

        // The workspace is usable afterwards.
        Assert.Equal(1, (await ws.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }

    [Fact]
    public async Task Cancellation_interrupts_the_statement()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ws.QueryAsync(Endless, [], null, cts.Token));
        Assert.Equal(1, (await ws.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }

    [Fact]
    public async Task Pause_interrupts_the_statement_with_PAUSED()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var running = ws.QueryAsync(Endless, [], null, Ct);
        await Task.Delay(300, Ct);
        fx.Pause.Pause();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => running);
        Assert.Equal(ErrorCode.Paused, ex.Code);

        fx.Pause.Resume();
        Assert.Equal(1, (await ws.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }

    [Fact]
    public async Task Concurrent_calls_of_one_session_are_safe()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE c (i BIGINT)");
        var tasks = Enumerable.Range(0, 20)
            .Select(i => i % 2 == 0
                ? ws.QueryAsync("INSERT INTO c VALUES (?)", [(long)i], null, Ct)
                : ws.QueryAsync("SELECT count(*) FROM c", [], null, Ct))
            .ToList();
        await Task.WhenAll(tasks);
        Assert.Equal(10, (await ws.ScalarAsync("SELECT count(*) FROM c"))!.GetValue<long>());
    }

    [Fact]
    public async Task A_waiting_call_times_out_with_a_busy_message()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var writer = await ws.CreateTableAsync("t", [new WorkspaceColumn("a", "INTEGER")], false, Ct);
        await using (writer)
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
                ws.QueryAsync("SELECT 1", [], new RequestedLimits(Timeout: TimeSpan.FromMilliseconds(200)), Ct));
            Assert.Equal(ErrorCode.Timeout, ex.Code);
            Assert.Contains("busy", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Agent_transaction_statements_do_not_break_the_workspace()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("COMMIT");
        await ws.QueryAsync("ROLLBACK");
        await ws.FailsAsync("BEGIN TRANSACTION", ErrorCode.QueryError);
        Assert.Equal(1, (await ws.ScalarAsync("SELECT 1"))!.GetValue<long>());
    }

    [Fact]
    public async Task Use_and_search_path_do_not_redirect_app_sql()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE real_table AS SELECT 1 AS x");
        await ws.QueryAsync("ATTACH ':memory:' AS scratch");
        await ws.QueryAsync("USE scratch");
        await ws.QueryAsync("CREATE TABLE scratch_table AS SELECT 2 AS y");

        var writer = await ws.CreateTableAsync("loaded", [new WorkspaceColumn("v", "INTEGER")], false, Ct);
        await using (writer)
        {
            writer.AppendRow([1]);
            await writer.CompleteAsync(Ct);
        }

        var names = (await ws.ListTablesAsync(Ct)).Select(t => t.Name).Order().ToList();
        Assert.Equal(["loaded", "real_table"], names);
        Assert.Equal(1, (await ws.ScalarAsync("SELECT count(*) FROM workspace.main.loaded"))!.GetValue<long>());
    }

    [Fact]
    public async Task Tables_in_other_schemas_are_listed_qualified()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE SCHEMA s");
        await ws.QueryAsync("CREATE TABLE s.t AS SELECT 1 AS x");
        var table = Assert.Single(await ws.ListTablesAsync(Ct));
        Assert.Equal("s.t", table.Name);
        Assert.Equal(1, table.RowCount);
    }
}
