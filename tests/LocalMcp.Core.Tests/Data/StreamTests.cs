using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Data;

/// <summary>IQueryRunner.StreamAsync, added for the workspace loader (Wave 2).</summary>
public sealed class StreamTests
{
    private const string TenRows = """
        CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT);
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10)
        INSERT INTO t SELECT i, 'row ' || i FROM n;
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Consumer_reads_every_row_with_profile_and_driver()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db);

        var (count, kind, profile) = await fixture.Runner.StreamAsync(
            new StreamRequest("LOCAL", "SELECT id FROM t WHERE id > ?", [2L]),
            async (ctx, token) =>
            {
                var n = 0;
                while (await ctx.Reader.ReadAsync(token))
                {
                    n++;
                }

                return (n, ctx.Driver.Kind, ctx.Profile.Name);
            },
            Ct);

        Assert.Equal(8, count);
        Assert.Equal(DatabaseKind.Sqlite, kind);
        Assert.Equal("local", profile);
    }

    [Fact]
    public async Task Stream_is_read_only()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db, writeMode: WriteMode.Allow);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runner.StreamAsync(
            new StreamRequest("local", "DELETE FROM t", []),
            async (ctx, token) => await ctx.Reader.ReadAsync(token),
            Ct));

        Assert.Equal(ErrorCode.ReadOnlyViolation, ex.Code);
        Assert.Equal(10, (await fixture.QueryAsync("SELECT count(*) AS n FROM t")).Rows[0]["n"]!.GetValue<long>());
    }

    [Fact]
    public async Task Unknown_profile_is_UNKNOWN_PROFILE() =>
        Assert.Equal(
            ErrorCode.UnknownProfile,
            (await Assert.ThrowsAsync<LocalMcpException>(() => new RunnerFixture(new TempSqliteDatabase(TenRows)).Runner.StreamAsync(
                new StreamRequest("missing", "SELECT 1", []),
                (_, _) => Task.FromResult(0),
                Ct))).Code);

    [Fact]
    public async Task Timeout_comes_from_the_load_ceiling_lowered_by_the_request()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runner.StreamAsync(
            new StreamRequest("local", "SELECT 1", [], Timeout: TimeSpan.FromMilliseconds(50)),
            async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return 0;
            },
            Ct));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
    }
}
