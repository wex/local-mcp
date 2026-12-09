using LocalMcp.Core.Contracts;
using Npgsql;

namespace LocalMcp.Core.Tests.Data.Postgres;

/// <summary>
/// The SPEC 7.2 study: which side effects PostgreSQL's read-only mode blocks and which it
/// does not. Every statement runs the way <c>db_query</c> runs it (read-only session,
/// <c>READ ONLY</c> transaction, rollback), as a superuser. Findings are written up in
/// <c>docs/read-only-postgresql.md</c>; keep the two in step.
/// </summary>
[Collection(PostgresServerGroup.Name)]
public sealed class PostgresReadOnlyIntegrationTests(PostgresServerFixture server)
{
    private static string Marker() => "m-" + Guid.NewGuid().ToString("N");

    private async Task<long> CountNotesAsync(string marker) =>
        await server.AdminScalarAsync<long>($"SELECT count(*) FROM lm.side_effects WHERE note = '{marker}'");

    private async Task AssertReadOnlyViolationAsync(string sql)
    {
        var e = await Assert.ThrowsAsync<PostgresException>(() => server.RunReadOnlyAsync(sql));
        Assert.Equal("25006", e.SqlState);
        var mapped = server.Driver.TranslateException(e);
        Assert.Equal(ErrorCode.ReadOnlyViolation, mapped?.Code);
    }

    // ---- Blocked ---------------------------------------------------------------------

    [Theory]
    [InlineData("INSERT INTO lm.side_effects (note) VALUES ('{0}')")]
    [InlineData("UPDATE lm.items SET name = '{0}'")]
    [InlineData("DELETE FROM lm.items")]
    [InlineData("MERGE INTO lm.side_effects t USING (SELECT '{0}' AS note) s ON false WHEN NOT MATCHED THEN INSERT (note) VALUES (s.note)")]
    [InlineData("TRUNCATE lm.side_effects")]
    [InlineData("WITH ins AS (INSERT INTO lm.side_effects (note) VALUES ('{0}') RETURNING id) SELECT id FROM ins")]
    [InlineData("SELECT lm.definer_insert('{0}')")]
    [InlineData("EXPLAIN ANALYZE INSERT INTO lm.side_effects (note) VALUES ('{0}')")]
    [InlineData("COPY lm.side_effects (note) FROM PROGRAM 'echo {0}'")]
    public async Task Writes_are_blocked(string template)
    {
        server.SkipIfUnavailable();
        var marker = Marker();
        await AssertReadOnlyViolationAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, marker));
        Assert.Equal(0, await CountNotesAsync(marker));
        Assert.Equal(1L, await server.AdminScalarAsync<long>("SELECT count(*) FROM lm.items WHERE name = 'seed'"));
    }

    [Theory]
    [InlineData("CREATE TABLE lm.blocked (id int)")]
    [InlineData("CREATE TEMP TABLE blocked_temp (id int)")]
    [InlineData("SELECT 1 AS x INTO lm.blocked_select_into")]
    [InlineData("ALTER TABLE lm.items ADD COLUMN blocked int")]
    [InlineData("DROP TABLE lm.side_effects")]
    [InlineData("CREATE INDEX blocked_idx ON lm.items (name)")]
    [InlineData("CREATE SCHEMA blocked_schema")]
    [InlineData("CREATE ROLE blocked_role")]
    [InlineData("GRANT SELECT ON lm.items TO PUBLIC")]
    [InlineData("COMMENT ON TABLE lm.items IS 'blocked'")]
    [InlineData("REFRESH MATERIALIZED VIEW lm.order_totals")]
    public async Task Ddl_is_blocked(string sql)
    {
        server.SkipIfUnavailable();
        await AssertReadOnlyViolationAsync(sql);
        Assert.Equal(0L, await server.AdminScalarAsync<long>(
            "SELECT count(*) FROM pg_class WHERE relname IN ('blocked', 'blocked_temp', 'blocked_select_into', 'blocked_idx')"));
    }

    [Theory]
    [InlineData("SELECT nextval('lm.counter')")]
    [InlineData("SELECT setval('lm.counter', 100)")]
    public async Task Sequence_changes_are_blocked(string sql)
    {
        server.SkipIfUnavailable();
        var before = await server.AdminScalarAsync<long>("SELECT last_value FROM lm.counter");
        await AssertReadOnlyViolationAsync(sql);
        Assert.Equal(before, await server.AdminScalarAsync<long>("SELECT last_value FROM lm.counter"));
    }

    [Fact]
    public async Task Alter_system_fails()
    {
        server.SkipIfUnavailable();

        // Refused before the read-only check: ALTER SYSTEM cannot run inside a transaction block.
        await Assert.ThrowsAsync<PostgresException>(() => server.RunReadOnlyAsync("ALTER SYSTEM SET work_mem = '77MB'"));
        Assert.NotEqual("77MB", await server.AdminScalarAsync<string>("SELECT coalesce((SELECT setting FROM pg_file_settings WHERE name = 'work_mem' AND sourcefile LIKE '%postgresql.auto.conf'), '')"));
    }

    [Fact]
    public async Task A_statement_cannot_switch_its_own_transaction_to_read_write()
    {
        server.SkipIfUnavailable();
        var marker = Marker();
        await Assert.ThrowsAsync<PostgresException>(() => server.RunReadOnlyAsync(
            $"DO $$ BEGIN SET LOCAL transaction_read_only = off; INSERT INTO lm.side_effects (note) VALUES ('{marker}'); END $$"));
        Assert.Equal(0, await CountNotesAsync(marker));

        await Assert.ThrowsAsync<PostgresException>(() => server.RunReadOnlyAsync(
            $"SELECT set_config('transaction_read_only', 'off', true), lm.definer_insert('{marker}')"));
        Assert.Equal(0, await CountNotesAsync(marker));
    }

    // ---- The two layers each hold on their own ----------------------------------------

    [Fact]
    public async Task Read_only_session_blocks_writes_without_a_read_only_transaction()
    {
        server.SkipIfUnavailable();
        var marker = Marker();
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        await using var command = new NpgsqlCommand($"INSERT INTO lm.side_effects (note) VALUES ('{marker}')", connection);
        var e = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        Assert.Equal("25006", e.SqlState);
        Assert.Equal(0, await CountNotesAsync(marker));
    }

    [Fact]
    public async Task Read_only_transaction_blocks_writes_on_a_read_write_session()
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var marker = Marker();
        await using var connection = await server.OpenAsync(AccessMode.ReadWrite);
        await using var transaction = await server.Driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, ct);
        await using var command = new NpgsqlCommand($"INSERT INTO lm.side_effects (note) VALUES ('{marker}')", connection, (NpgsqlTransaction)transaction);
        var e = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(ct));
        Assert.Equal("25006", e.SqlState);
        await transaction.RollbackAsync(ct);
        Assert.Equal(0, await CountNotesAsync(marker));
    }

    [Fact]
    public async Task Pooled_connections_keep_their_mode()
    {
        server.SkipIfUnavailable();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("on", await ShowAsync(AccessMode.ReadOnly));
            Assert.Equal("off", await ShowAsync(AccessMode.ReadWrite));
        }

        async Task<string> ShowAsync(AccessMode mode)
        {
            await using var connection = await server.OpenAsync(mode);
            await using var command = new NpgsqlCommand("SHOW default_transaction_read_only", connection);
            return (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }
    }

    [Fact]
    public async Task Session_state_left_on_a_read_write_connection_is_reset_before_reuse()
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;

        // A committed db_exec can change session settings; the next user of the pooled
        // connection must not see them.
        int pid;
        await using (var connection = await server.OpenAsync(AccessMode.ReadWrite))
        {
            await using var set = new NpgsqlCommand("SET work_mem = '1234kB'", connection);
            await set.ExecuteNonQueryAsync(ct);
            await using var command = new NpgsqlCommand("SELECT pg_backend_pid()", connection);
            pid = (int)(await command.ExecuteScalarAsync(ct))!;
        }

        await using (var connection = await server.OpenAsync(AccessMode.ReadWrite))
        {
            await using var command = new NpgsqlCommand("SELECT pg_backend_pid(), current_setting('work_mem')", connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            if (reader.GetInt32(0) == pid)
            {
                Assert.NotEqual("1234kB", reader.GetString(1));
            }
        }
    }

    // ---- Reverted by the rollback ------------------------------------------------------

    [Theory]
    [InlineData("SET default_transaction_read_only = off")]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE")]
    [InlineData("SELECT set_config('default_transaction_read_only', 'off', false)")]
    [InlineData("RESET ALL")]
    public async Task Turning_the_session_default_off_does_not_outlive_the_statement(string sql)
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var marker = Marker();
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);

        // Allowed: SET is not a write. The rollback undoes it.
        await server.QueryOnAsync(connection, sql);

        await using var show = new NpgsqlCommand("SHOW default_transaction_read_only", connection);
        Assert.Equal("on", (string)(await show.ExecuteScalarAsync(ct))!);

        await using var insert = new NpgsqlCommand($"INSERT INTO lm.side_effects (note) VALUES ('{marker}')", connection);
        var e = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync(ct));
        Assert.Equal("25006", e.SqlState);
    }

    [Fact]
    public async Task Session_settings_are_allowed_but_rolled_back()
    {
        server.SkipIfUnavailable();
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        await server.QueryOnAsync(connection, "SET work_mem = '1234kB'");
        await server.QueryOnAsync(connection, "SELECT set_config('lm.custom', 'x', false)");
        var rows = await server.QueryOnAsync(connection, "SELECT current_setting('work_mem'), coalesce(current_setting('lm.custom', true), '')");
        Assert.NotEqual("1234kB", rows[0][0].Clr);
        Assert.Equal(string.Empty, rows[0][1].Clr);
    }

    [Fact]
    public async Task Notify_is_allowed_but_the_rollback_discards_it()
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var channel = "lm_" + Guid.NewGuid().ToString("N")[..12];
        await using var listener = await server.OpenAdminAsync();
        var payloads = new List<string>();
        listener.Notification += (_, n) => payloads.Add(n.Payload);
        await using (var listen = new NpgsqlCommand($"LISTEN {channel}", listener))
        {
            await listen.ExecuteNonQueryAsync(ct);
        }

        await server.RunReadOnlyAsync($"NOTIFY {channel}, 'rolled-back'");
        await server.RunReadOnlyAsync($"SELECT 1 FROM pg_notify('{channel}', 'rolled-back-too')");
        Assert.False(await listener.WaitAsync(TimeSpan.FromSeconds(1), ct));
        Assert.Empty(payloads);

        // Control: read-only mode itself does not refuse NOTIFY; a committed read-only
        // transaction delivers it. Only the pipeline's rollback stops it.
        await using (var connection = await server.OpenAsync(AccessMode.ReadOnly))
        {
            await using var transaction = await server.Driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, ct);
            await using var notify = new NpgsqlCommand($"NOTIFY {channel}, 'committed'", connection, (NpgsqlTransaction)transaction);
            await notify.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }

        Assert.True(await listener.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(["committed"], payloads);
    }

    // ---- Not blocked -------------------------------------------------------------------

    [Fact]
    public async Task Session_advisory_locks_survive_the_rollback()
    {
        server.SkipIfUnavailable();
        const long key = 424242;
        await using var connection = await server.OpenAsync(AccessMode.ReadOnly);
        await server.QueryOnAsync(connection, "SELECT 1 FROM pg_advisory_lock($1)", key);
        try
        {
            Assert.False(await server.AdminScalarAsync<bool>($"SELECT pg_try_advisory_xact_lock({key})"));
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", connection);
            await unlock.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        // Transaction-level advisory locks end with the rollback.
        await server.QueryOnAsync(connection, "SELECT 1 FROM pg_advisory_xact_lock($1)", key + 1);
        Assert.True(await server.AdminScalarAsync<bool>($"SELECT pg_try_advisory_xact_lock({key + 1})"));
    }

    [Fact]
    public async Task Lock_table_is_allowed_for_the_statement()
    {
        server.SkipIfUnavailable();
        await server.RunReadOnlyAsync("LOCK TABLE lm.side_effects IN ACCESS EXCLUSIVE MODE");

        // Released at the rollback.
        Assert.Equal(0L, await server.AdminScalarAsync<long>(
            "SELECT count(*) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname = 'side_effects' AND l.mode = 'AccessExclusiveLock'"));
    }

    [Fact]
    public async Task Dblink_writes_through_its_own_read_write_session()
    {
        server.SkipIfUnavailable();
        var marker = Marker();
        var target = $"dbname={server.DatabaseName} user={server.UserName} password={server.Secret}";
        await server.RunReadOnlyAsync(
            $"SELECT dblink_exec('{target}', 'INSERT INTO lm.side_effects (note) VALUES (''{marker}'')')");
        Assert.Equal(1, await CountNotesAsync(marker));
    }

    [Fact]
    public async Task Copy_to_program_runs_a_shell_command()
    {
        server.SkipIfUnavailable();
        var marker = Marker();
        var file = $"/tmp/{marker}.txt";
        await server.RunReadOnlyAsync($"COPY (SELECT '{marker}') TO PROGRAM 'cat > {file}'");
        Assert.Contains(marker, await server.AdminScalarAsync<string>($"SELECT pg_read_file('{file}')"), StringComparison.Ordinal);

        // COPY TO a server file is the same: allowed.
        var file2 = $"/tmp/{marker}-2.txt";
        await server.RunReadOnlyAsync($"COPY (SELECT '{marker}') TO '{file2}'");
        Assert.Contains(marker, await server.AdminScalarAsync<string>($"SELECT pg_read_file('{file2}')"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Terminating_another_backend_is_allowed()
    {
        server.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        var victimConnectionString = new NpgsqlConnectionStringBuilder(server.AdminConnectionString) { Pooling = false }.ConnectionString;
        await using var victim = new NpgsqlConnection(victimConnectionString);
        await victim.OpenAsync(ct);
        var pid = victim.ProcessID;

        var rows = await server.QueryAsync("SELECT pg_terminate_backend($1::int, 5000)", (long)pid);
        Assert.Equal(true, rows[0][0].Clr);

        await using var probe = new NpgsqlCommand("SELECT 1", victim);
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => probe.ExecuteScalarAsync(ct));
    }
}
