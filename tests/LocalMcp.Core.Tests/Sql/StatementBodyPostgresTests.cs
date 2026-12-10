using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Tests.Data.Postgres;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Sql;

/// <summary>
/// PostgreSQL function and procedure bodies through the real pipeline (lexer, query runner,
/// driver) against a real server. Skipped without Docker; runs in CI.
/// </summary>
/// <remarks>
/// Npgsql splits a command without parameters on every ';' outside quotes, and does not know
/// BEGIN ATOMIC: it sends "CREATE ... BEGIN ATOMIC SELECT 1" and "END" as two statements of one
/// batch, the first fails with a syntax error and the batch stops. Seen with Npgsql 10.0.4
/// against a fake server. Turning off the AppContext switch <c>Npgsql.EnableSqlRewriting</c>
/// makes Npgsql send the text whole (and makes the server refuse a second statement). Until the
/// driver does that, the BEGIN ATOMIC tests check that the call fails without side effects.
/// </remarks>
[Collection(PostgresServerGroup.Name)]
public sealed class StatementBodyPostgresTests(PostgresServerFixture server) : IDisposable
{
    private readonly PauseState _pause = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>True when Npgsql sends a command without parameters as written.</summary>
    private static bool NpgsqlSendsTextWhole =>
        AppContext.TryGetSwitch("Npgsql.EnableSqlRewriting", out var enabled) && !enabled;

    [Fact]
    public async Task Dollar_quoted_function_bodies_work()
    {
        server.SkipIfUnavailable();
        var name = Unique("lm_body_dollar");
        await ExecAsync($"CREATE FUNCTION lm.{name}(a int) RETURNS int LANGUAGE sql AS $$ SELECT 1; SELECT a + 1 $$;");

        var result = await QueryAsync($"SELECT lm.{name}(2) AS v");
        Assert.Equal("3", result.Rows[0]["v"]!.ToJsonString());
    }

    [Fact]
    public async Task Begin_atomic_function_and_procedure()
    {
        server.SkipIfUnavailable();
        var function = Unique("lm_body_f");
        var procedure = Unique("lm_body_p");
        var functionSql = $"""
            CREATE FUNCTION lm.{function}(a int) RETURNS int LANGUAGE sql
            BEGIN ATOMIC
              SELECT CASE WHEN a > 0 THEN a + 1 ELSE 0 END;
            END
            """;
        var procedureSql = $"""
            CREATE PROCEDURE lm.{procedure}(note text) LANGUAGE sql
            BEGIN ATOMIC
              INSERT INTO lm.side_effects (note) VALUES (note || ' 1; END');
              INSERT INTO lm.side_effects (note) VALUES (note || ' 2');
            END;
            """;

        if (!NpgsqlSendsTextWhole)
        {
            var error = await Assert.ThrowsAsync<LocalMcpException>(() => ExecAsync(functionSql));
            TestContext.Current.TestOutputHelper?.WriteLine($"BEGIN ATOMIC with Npgsql SQL rewriting on: {error.Code}: {error.Message}");
            Assert.Equal(ErrorCode.QueryError, error.Code);
            Assert.Equal(0L, await server.AdminScalarAsync<long>($"SELECT count(*) FROM pg_proc WHERE proname = '{function}'"));
            return;
        }

        await ExecAsync(functionSql);
        await ExecAsync(procedureSql);

        var result = await QueryAsync($"SELECT lm.{function}(2) AS v");
        Assert.Equal("3", result.Rows[0]["v"]!.ToJsonString());

        var tag = Unique("tag");
        await ExecAsync($"CALL lm.{procedure}(?)", tag);
        Assert.Equal(2L, await server.AdminScalarAsync<long>($"SELECT count(*) FROM lm.side_effects WHERE note LIKE '{tag}%'"));
    }

    [Fact]
    public async Task A_second_statement_after_a_body_is_rejected_before_anything_is_sent()
    {
        server.SkipIfUnavailable();
        var function = Unique("lm_body_two");
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExecAsync(
            $"CREATE FUNCTION lm.{function}() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END; DROP TABLE lm.side_effects"));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(0L, await server.AdminScalarAsync<long>($"SELECT count(*) FROM pg_proc WHERE proname = '{function}'"));
        Assert.Equal(1L, await server.AdminScalarAsync<long>("SELECT count(*) FROM pg_tables WHERE schemaname = 'lm' AND tablename = 'side_effects'"));
    }

    [Fact]
    public async Task Creating_a_function_in_a_read_only_call_fails()
    {
        server.SkipIfUnavailable();
        var dollar = Unique("lm_body_ro");
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => QueryAsync(
            $"CREATE FUNCTION lm.{dollar}() RETURNS int LANGUAGE sql AS $$ SELECT 1; SELECT 2 $$"));
        Assert.Equal(ErrorCode.ReadOnlyViolation, ex.Code);

        var atomic = Unique("lm_body_ro_atomic");
        ex = await Assert.ThrowsAsync<LocalMcpException>(() => QueryAsync(
            $"CREATE FUNCTION lm.{atomic}() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END"));
        if (NpgsqlSendsTextWhole)
        {
            Assert.Equal(ErrorCode.ReadOnlyViolation, ex.Code);
        }

        Assert.Equal(0L, await server.AdminScalarAsync<long>($"SELECT count(*) FROM pg_proc WHERE proname IN ('{dollar}', '{atomic}')"));
    }

    public void Dispose() => _pause.Dispose();

    private static string Unique(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..10];

    private async Task<QueryRunner> RunnerAsync()
    {
        var secrets = new InMemorySecretStore();
        if (server.Secret is { } secret)
        {
            await secrets.SetAsync(server.Profile.Id, secret, Ct);
        }

        return new QueryRunner(new InMemoryProfileStore(server.Profile), secrets, [server.Driver], new SqlPreparer(), _pause, TimeProvider.System);
    }

    private async Task<ExecResult> ExecAsync(string sql, params object?[] parameters) =>
        await (await RunnerAsync()).ExecAsync(new StatementRequest(server.Profile.Name, sql, parameters), Ct);

    private async Task<QueryResult> QueryAsync(string sql) =>
        await (await RunnerAsync()).QueryAsync(new StatementRequest(server.Profile.Name, sql, []), Ct);
}
