using System.Numerics;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>CreateTableAsync and IWorkspaceTableWriter: appender, types, replace semantics.</summary>
public sealed class WorkspaceWriterTests
{
    private static CancellationToken Ct => WorkspaceFixture.Ct;

    [Fact]
    public async Task Writes_every_contract_type()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        WorkspaceColumn[] columns =
        [
            new("b", "BOOLEAN"), new("i8", "TINYINT"), new("i16", "SMALLINT"), new("i32", "INTEGER"), new("i64", "BIGINT"),
            new("u8", "UTINYINT"), new("u16", "USMALLINT"), new("u32", "UINTEGER"), new("u64", "UBIGINT"), new("h", "HUGEINT"),
            new("f", "FLOAT"), new("d", "DOUBLE"), new("m", "DECIMAL(18,4)"), new("wide", "DECIMAL(38,10)"), new("s", "VARCHAR"),
            new("blob", "BLOB"), new("g", "UUID"), new("dt", "DATE"), new("tm", "TIME"), new("ts", "TIMESTAMP"),
            new("tz", "TIMESTAMP WITH TIME ZONE"), new("iv", "INTERVAL"), new("j", "JSON"),
        ];
        var guid = Guid.NewGuid();
        var writer = await ws.CreateTableAsync("all_types", columns, false, Ct);
        await using (writer)
        {
            writer.AppendRow([
                true, (sbyte)-8, (short)-16, -32, -64L, (byte)8, (ushort)16, 32u, ulong.MaxValue, BigInteger.Parse("170141183460469231731687303715884105727", System.Globalization.CultureInfo.InvariantCulture),
                1.5f, 2.25d, 12345.6789m, "1234567890123456789012345678.1234567891", "text",
                new byte[] { 1, 2, 3 }, guid, new DateOnly(2024, 1, 2), new TimeOnly(10, 11, 12), new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified),
                new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)), "1 year 2 months 3 days 04:05:06", "{\"a\":[1,2]}",
            ]);
            writer.AppendRow(new object?[columns.Length]);
            writer.AppendRow([
                "false", 1L, 2L, 3L, "4", 5L, 6L, 7L, "8", 9L,
                "NaN", "Infinity", "0.0001", 1.5m, 12L,
                null, guid.ToString(), "2024-02-29", "23:59:59.999999", "2024-01-02T03:04:05.123456",
                "2024-01-02T03:04:05Z", TimeSpan.FromHours(30), "null",
            ]);
            Assert.Equal(3, writer.RowCount);
            var table = await writer.CompleteAsync(Ct);
            Assert.Equal(3, table.RowCount);
            Assert.Equal("DECIMAL(38,10)", table.Columns.Single(c => c.Name == "wide").Type);
            Assert.Equal("INTERVAL", table.Columns.Single(c => c.Name == "iv").Type);
            Assert.Equal("JSON", table.Columns.Single(c => c.Name == "j").Type);
        }

        var rows = (await ws.QueryAsync("SELECT * FROM all_types ORDER BY i8 NULLS FIRST")).Rows;
        var nulls = rows[0];
        Assert.All(columns, c => Assert.Null(nulls[c.Name]));

        var first = rows[1];
        Assert.Equal("18446744073709551615", first["u64"]!.GetValue<string>());
        Assert.Equal("170141183460469231731687303715884105727", first["h"]!.GetValue<string>());
        Assert.Equal("12345.6789", first["m"]!.GetValue<string>());
        Assert.Equal("1234567890123456789012345678.1234567891", first["wide"]!.GetValue<string>());
        Assert.Equal(guid.ToString(), first["g"]!.GetValue<string>());
        Assert.Equal("2024-01-02T03:04:05", first["ts"]!.GetValue<string>());
        Assert.Equal("2024-01-02T01:04:05Z", first["tz"]!.GetValue<string>());
        Assert.Equal("P1Y2M3DT4H5M6S", first["iv"]!.GetValue<string>());
        Assert.Equal("{\"a\":[1,2]}", first["j"]!.GetValue<string>());

        var third = rows[2];
        Assert.False(third["b"]!.GetValue<bool>());
        Assert.Equal("0.0001", third["m"]!.GetValue<string>());
        Assert.Equal("1.5000000000", third["wide"]!.GetValue<string>());
        Assert.Equal("NaN", third["f"]!.GetValue<string>());
        Assert.Equal("2024-02-29", third["dt"]!.GetValue<string>());
        Assert.Equal("2024-01-02T03:04:05.123456", third["ts"]!.GetValue<string>());
        Assert.Equal("2024-01-02T03:04:05Z", third["tz"]!.GetValue<string>());
        Assert.Equal("PT30H", third["iv"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("TINYINT", 300L)]
    [InlineData("UTINYINT", -1L)]
    [InlineData("INTEGER", 1.5)]
    [InlineData("DECIMAL(5,2)", "12345.6")]
    [InlineData("DATE", "not a date")]
    [InlineData("BOOLEAN", 2L)]
    [InlineData("UUID", "nope")]
    [InlineData("BLOB", "text")]
    public async Task A_value_that_does_not_fit_is_QUERY_ERROR_and_leaves_no_row(string type, object value)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var writer = await ws.CreateTableAsync("t", [new WorkspaceColumn("ok", "INTEGER"), new WorkspaceColumn("v", type)], false, Ct);
        await using (writer)
        {
            var ex = Assert.Throws<LocalMcpException>(() => writer.AppendRow([1, value]));
            Assert.Equal(ErrorCode.QueryError, ex.Code);
            Assert.Contains("'v'", ex.Message, StringComparison.Ordinal);
            Assert.Equal(0, writer.RowCount);
            await writer.CompleteAsync(Ct);
        }

        Assert.Equal(0, (await ws.ScalarAsync("SELECT count(*) FROM t"))!.GetValue<long>());
    }

    [Fact]
    public async Task Replace_happens_only_on_complete()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 'old' AS v");

        var writer = await ws.CreateTableAsync("T", [new WorkspaceColumn("v", "VARCHAR")], replace: true, Ct);
        await using (writer)
        {
            writer.AppendRow(["new"]);

            // Not even other calls see the new table before completion (they wait).
            var pending = ws.QueryAsync("SELECT v FROM t", [], null, Ct);
            await Task.Delay(100, Ct);
            Assert.False(pending.IsCompleted);

            await writer.CompleteAsync(Ct);
            Assert.Equal("new", (await pending).Rows[0]["v"]!.GetValue<string>());
        }

        var table = Assert.Single(await ws.ListTablesAsync(Ct));
        Assert.Equal("T", table.Name);
    }

    [Fact]
    public async Task Dispose_without_complete_drops_the_new_table_and_keeps_the_old()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 'old' AS v");

        var writer = await ws.CreateTableAsync("t", [new WorkspaceColumn("v", "VARCHAR")], replace: true, Ct);
        await using (writer)
        {
            writer.AppendRow(["new"]);
        }

        Assert.Equal("old", (await ws.ScalarAsync("SELECT v FROM t"))!.GetValue<string>());

        writer = await ws.CreateTableAsync("fresh", [new WorkspaceColumn("v", "VARCHAR")], replace: false, Ct);
        await writer.DisposeAsync();
        Assert.Equal(["t"], (await ws.ListTablesAsync(Ct)).Select(t => t.Name));
        Assert.Equal(1, (await ws.ScalarAsync("SELECT count(*) FROM duckdb_tables()"))!.GetValue<long>());
    }

    [Fact]
    public async Task An_existing_table_or_view_without_replace_is_USAGE()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        await ws.QueryAsync("CREATE TABLE t AS SELECT 1 AS x");
        await ws.QueryAsync("CREATE VIEW v AS SELECT 1 AS x");

        foreach (var name in new[] { "t", "T", "v" })
        {
            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.CreateTableAsync(name, [new WorkspaceColumn("a", "INTEGER")], false, Ct));
            Assert.Equal(ErrorCode.Usage, ex.Code);
        }

        // The gate was released after each failure.
        var writer = await ws.CreateTableAsync("v", [new WorkspaceColumn("a", "INTEGER")], true, Ct);
        await using (writer)
        {
            writer.AppendRow([5]);
            await writer.CompleteAsync(Ct);
        }

        Assert.Equal(5, (await ws.ScalarAsync("SELECT a FROM v"))!.GetValue<long>());
    }

    [Theory]
    [InlineData("INTEGER); DROP TABLE x; --")]
    [InlineData("VARCHAR DEFAULT 'x'")]
    [InlineData("")]
    [InlineData("DECIMAL(40,2)")]
    public async Task Unsafe_or_invalid_column_types_are_USAGE(string type)
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.CreateTableAsync("t", [new WorkspaceColumn("a", type)], false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public async Task Duplicate_column_names_are_USAGE()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ws.CreateTableAsync("t", [new WorkspaceColumn("a", "INTEGER"), new WorkspaceColumn("A", "INTEGER")], false, Ct));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public async Task Column_names_are_quoted()
    {
        await using var fx = new WorkspaceFixture();
        var ws = await fx.GetAsync();
        var writer = await ws.CreateTableAsync("t", [new WorkspaceColumn("select", "INTEGER"), new WorkspaceColumn("a \"b\"", "VARCHAR")], false, Ct);
        await using (writer)
        {
            writer.AppendRow([1, "x"]);
            var table = await writer.CompleteAsync(Ct);
            Assert.Equal(["select", "a \"b\""], table.Columns.Select(c => c.Name));
        }
    }
}
