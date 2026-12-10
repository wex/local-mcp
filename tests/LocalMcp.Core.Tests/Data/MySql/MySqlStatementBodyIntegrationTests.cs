using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Sql;
using LocalMcp.Testing;
using MySqlConnector;

namespace LocalMcp.Core.Tests.Data.MySql;

/// <summary>
/// Routine, trigger and event bodies that contain ';' (SPEC 5), against MySQL 8.4, MariaDB 10.6
/// and 11.4 (one container per engine, shared with the other driver tests). Skipped without
/// Docker; runs in CI.
/// </summary>
public abstract partial class MySqlDriverIntegrationTests
{
    /// <summary>
    /// MySqlConnector sends the whole text as one COM_QUERY, and the server parses a compound
    /// body as part of the CREATE statement (DELIMITER is a mysql client feature). If the server
    /// split at the first ';', the SET would run when the procedure is created.
    /// </summary>
    [Fact]
    public async Task Server_reads_a_compound_body_as_one_statement()
    {
        RequireServer();
        var proc = Unique("body_one");
        await using var connection = new MySqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using (var create = new MySqlCommand($"CREATE PROCEDURE {proc}() BEGIN SET @lm_body_ran = 1; SELECT 2; END", connection))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        await using var check = new MySqlCommand("SELECT @lm_body_ran", connection);
        Assert.True(await check.ExecuteScalarAsync(Ct) is null or DBNull, "The body must not run when the procedure is created.");
        var definition = (string?)await AdminScalarAsync($"SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'test' AND ROUTINE_NAME = '{proc}'");
        Assert.Contains("SELECT 2", definition, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Procedure_function_trigger_and_event_bodies_run_through_the_pipeline()
    {
        RequireServer();
        using var pause = new PauseState();
        var (runner, profile) = await BodyRunnerAsync(pause);
        var t = Unique("body_t");
        var proc = Unique("body_p");
        var func = Unique("body_f");
        var trigger = Unique("body_tr");
        var evt = Unique("body_ev");

        await Exec(runner, profile, $"CREATE TABLE {t} (id INT PRIMARY KEY, v INT NULL, note VARCHAR(40))");
        await Exec(runner, profile, $"""
            CREATE PROCEDURE {proc}(IN n INT)
            BEGIN
              DECLARE i INT DEFAULT 0;
              DECLARE CONTINUE HANDLER FOR SQLSTATE '23000' SET @lm_dup = 1;
              lbl: WHILE i < n DO
                SET i = i + 1;
                INSERT INTO {t} (id, v, note) VALUES (i, i, CASE WHEN i % 2 = 0 THEN 'even' ELSE 'odd' END);
              END WHILE lbl;
            END;
            """);
        await Exec(runner, profile, $"""
            CREATE FUNCTION {func}(a INT) RETURNS VARCHAR(20) DETERMINISTIC
            BEGIN
              IF a > 0 THEN RETURN CONCAT('pos;', REPEAT('x', a));
              ELSEIF a < 0 THEN RETURN 'neg';
              END IF;
              RETURN IF(a = 0, 'zero', 'END');
            END
            """);
        await Exec(runner, profile, $"""
            CREATE TRIGGER {trigger} BEFORE INSERT ON {t} FOR EACH ROW
            BEGIN
              IF NEW.v IS NULL THEN SET NEW.v = -1; END IF;
              SET NEW.note = CONCAT(COALESCE(NEW.note, ''), '; END');
            END
            """);
        await Exec(runner, profile, $"""
            CREATE EVENT {evt} ON SCHEDULE AT CURRENT_TIMESTAMP + INTERVAL 1 DAY DISABLE
            DO BEGIN DELETE FROM {t} WHERE id < 0; DELETE FROM {t} WHERE id > 1000; END
            """);

        await Exec(runner, profile, $"CALL {proc}(?)", 3L);
        Assert.Equal(3L, await CountAsync($"SELECT COUNT(*) FROM {t}"));
        Assert.Equal(1L, await CountAsync($"SELECT COUNT(*) FROM {t} WHERE id = 2 AND note = 'even; END'"));

        await Exec(runner, profile, $"INSERT INTO {t} (id) VALUES (?)", 10L);
        Assert.Equal(1L, await CountAsync($"SELECT COUNT(*) FROM {t} WHERE id = 10 AND v = -1 AND note = '; END'"));

        var rows = await runner.QueryAsync(new StatementRequest(profile.Name, $"SELECT {func}(2) AS a, {func}(-1) AS b, {func}(0) AS c", []), Ct);
        Assert.Equal("pos;xx", rows.Rows[0]["a"]!.GetValue<string>());
        Assert.Equal("neg", rows.Rows[0]["b"]!.GetValue<string>());
        Assert.Equal("zero", rows.Rows[0]["c"]!.GetValue<string>());

        var definition = (string?)await AdminScalarAsync($"SELECT EVENT_DEFINITION FROM information_schema.EVENTS WHERE EVENT_SCHEMA = 'test' AND EVENT_NAME = '{evt}'");
        Assert.Contains("id > 1000", definition, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_statement_around_a_body_is_rejected_before_anything_runs()
    {
        RequireServer();
        using var pause = new PauseState();
        var (runner, profile) = await BodyRunnerAsync(pause);
        var keep = Unique("body_keep");
        var proc = Unique("body_two");
        await AdminAsync($"CREATE TABLE {keep} (id INT)");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() =>
            Exec(runner, profile, $"CREATE PROCEDURE {proc}() BEGIN SELECT 1; END; DROP TABLE {keep}"));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.True(await TableExistsAsync(keep));
        Assert.Equal(0L, await CountAsync($"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'test' AND ROUTINE_NAME = '{proc}'"));

        // The driver's own check, for text that did not come through the lexer.
        await using var connection = await OpenAsync(AccessMode.ReadWrite);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE PROCEDURE {proc}() BEGIN SELECT 1; END; DROP TABLE {keep}";
        Assert.Equal(ErrorCode.Usage, Assert.Throws<LocalMcpException>(() => _driver.BindParameters(command, [])).Code);
    }

    /// <summary>
    /// Why the header has to be read, not just searched for BEGIN: a procedure named
    /// <c>begin</c> with a one-statement body ends at the first ';' on the server, and the rest
    /// runs as more statements. The lexer and the driver reject it; the raw server behaviour is
    /// logged.
    /// </summary>
    [Fact]
    public async Task A_routine_named_begin_does_not_open_a_body()
    {
        RequireServer();
        var sql = "CREATE PROCEDURE begin() SELECT 1; SET @lm_split = 7; END";

        using var pause = new PauseState();
        var (runner, profile) = await BodyRunnerAsync(pause);
        Assert.Equal(ErrorCode.Usage, (await Assert.ThrowsAsync<LocalMcpException>(() => Exec(runner, profile, sql))).Code);

        await using (var driverConnection = await OpenAsync(AccessMode.ReadWrite))
        await using (var driverCommand = driverConnection.CreateCommand())
        {
            driverCommand.CommandText = sql;
            Assert.Equal(ErrorCode.Usage, Assert.Throws<LocalMcpException>(() => _driver.BindParameters(driverCommand, [])).Code);
        }

        await using var connection = new MySqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(Ct);
        string outcome;
        try
        {
            await using var command = new MySqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.NextResultAsync(Ct))
            {
            }

            outcome = "no error";
        }
        catch (MySqlException e)
        {
            outcome = $"error {e.Number}";
        }

        await using (var check = new MySqlCommand("SELECT @lm_split", connection))
        {
            var split = await check.ExecuteScalarAsync(Ct);
            Log($"Raw server, procedure named begin: {outcome}; second statement ran: {split is not null and not DBNull}");
        }

        await using var drop = new MySqlCommand("DROP PROCEDURE IF EXISTS `begin`", connection);
        await drop.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task Creating_a_routine_in_a_read_only_call_fails()
    {
        RequireServer();
        using var pause = new PauseState();
        var (runner, profile) = await BodyRunnerAsync(pause);
        var t = Unique("body_ro_t");
        var proc = Unique("body_ro");
        await AdminAsync($"CREATE TABLE {t} (id INT)");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runner.QueryAsync(
            new StatementRequest(profile.Name, $"CREATE PROCEDURE {proc}() BEGIN SET SESSION TRANSACTION READ WRITE; DROP TABLE {t}; END", []),
            Ct));
        Log($"CREATE PROCEDURE in a read-only call: {ex.Code}: {ex.Message}");
        if (!server.IsMariaDb)
        {
            Assert.Equal(ErrorCode.ReadOnlyViolation, ex.Code);
        }

        Assert.Equal(0L, await CountAsync($"SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'test' AND ROUTINE_NAME = '{proc}'"));
        Assert.True(await TableExistsAsync(t));
    }

    private async Task<(QueryRunner Runner, Profile Profile)> BodyRunnerAsync(PauseState pause)
    {
        var profile = Profile with { WriteMode = WriteMode.Allow };
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.Id, MySqlServerFixture.Password, Ct);
        var runner = new QueryRunner(new InMemoryProfileStore(profile), secrets, [_driver], new SqlPreparer(), pause, TimeProvider.System);
        return (runner, profile);
    }

    private static Task<ExecResult> Exec(QueryRunner runner, Profile profile, string sql, params object?[] parameters) =>
        runner.ExecAsync(new StatementRequest(profile.Name, sql, parameters), Ct);

}
