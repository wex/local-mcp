using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data.MySql;
using LocalMcp.Testing;
using MySqlConnector;

namespace LocalMcp.Core.Tests.Data.MySql;

public sealed class MySql84DriverTests(MySql84Fixture server) : MySqlDriverIntegrationTests(server), IClassFixture<MySql84Fixture>;

public sealed class MariaDb106DriverTests(MariaDb106Fixture server) : MySqlDriverIntegrationTests(server), IClassFixture<MariaDb106Fixture>;

public sealed class MariaDb114DriverTests(MariaDb114Fixture server) : MySqlDriverIntegrationTests(server), IClassFixture<MariaDb114Fixture>;

/// <summary>
/// Integration tests against a real server in a container (Testcontainers). They skip when
/// Docker is not available. The side-effect tests back <c>docs/read-only-mysql.md</c>;
/// each logs what the server did to the test output.
/// </summary>
public abstract partial class MySqlDriverIntegrationTests(MySqlServerFixture server)
{
    private readonly MySqlDriver _driver = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Profile Profile => new() { Name = "it", Kind = DatabaseKind.MySql, ConnectionString = server.ConnectionString };

    // ---------------------------------------------------------------- connect

    [Fact]
    public async Task Connects_in_both_modes()
    {
        RequireServer();
        var rows = await QueryReadOnlyAsync("SELECT 1 AS one, VERSION() AS v");
        Assert.Equal(1L, Convert.ToInt64(rows[0]["one"].Clr, CultureInfo.InvariantCulture));
        Assert.Equal(server.IsMariaDb, ((string)rows[0]["v"].Clr!).Contains("MariaDB", StringComparison.OrdinalIgnoreCase));

        await using var connection = await OpenAsync(AccessMode.ReadWrite);
        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task Wrong_password_is_connection_failed_without_secrets()
    {
        RequireServer();
        const string wrong = "Wrong-Pw-Not-This-One";
        var ex = await Record.ExceptionAsync(() => _driver.OpenAsync(Profile, wrong, AccessMode.ReadOnly, Ct));
        var translated = _driver.TranslateException(ex!);
        Assert.NotNull(translated);
        Assert.Equal(ErrorCode.ConnectionFailed, translated.Code);
        Assert.DoesNotContain(wrong, translated.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(MySqlServerFixture.Password, translated.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(server.ConnectionString, translated.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_database_is_connection_failed()
    {
        RequireServer();
        var profile = Profile with { ConnectionString = new MySqlConnectionStringBuilder(server.ConnectionString) { Database = "no_such_db" }.ConnectionString };
        var ex = await Record.ExceptionAsync(() => _driver.OpenAsync(profile, MySqlServerFixture.Password, AccessMode.ReadOnly, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, _driver.TranslateException(ex!)?.Code);
    }

    // ---------------------------------------------------------------- types

    [Fact]
    public async Task Every_type_family_is_mapped()
    {
        RequireServer();
        var t = Unique("types");
        await AdminAsync(
            $"""
            CREATE TABLE {t} (
              i INT, bi BIGINT, bu BIGINT UNSIGNED, bus BIGINT UNSIGNED, ti TINYINT, tu TINYINT UNSIGNED, b BOOLEAN,
              d DECIMAL(65,30), f FLOAT, dbl DOUBLE, vc VARCHAR(20), tx TEXT, ch CHAR(36),
              en ENUM('a','b'), st SET('x','y'), js JSON,
              dt DATETIME(6), ts TIMESTAMP NULL, da DATE, tm TIME(6), yr YEAR, bt BIT(8),
              bl BLOB, vb VARBINARY(4), nul INT NULL)
            """,
            $$"""
            INSERT INTO {{t}} VALUES (
              42, 9007199254740993, 18446744073709551615, 5, -5, 250, TRUE,
              '12345678901234567890123456789012345.123456789012345678901234567890', 0.1, 1.5, 'héllo', 'long text',
              '123e4567-e89b-12d3-a456-426614174000',
              'b', 'x,y', '{"a": [1, 2, {"b": null}]}',
              '2024-02-29 13:14:15.123456', '2024-01-02 03:04:05', '2024-01-02', '-838:59:59', 2024, b'10100101',
              0x0102, 0x0A0B, NULL)
            """);

        var row = Assert.Single(await QueryReadOnlyAsync($"SELECT * FROM {t}"));

        Assert.Equal(42, Convert.ToInt32(Unhandled(row["i"]), CultureInfo.InvariantCulture));

        Assert.Equal("BIGINT", row["bi"].Type);
        Assert.Equal(9_007_199_254_740_993L, Unhandled(row["bi"]));

        Assert.Equal("BIGINT UNSIGNED", row["bu"].Type);
        Assert.Equal("18446744073709551615", Handled(row["bu"]).GetValue<string>());
        Assert.Equal(5L, Handled(row["bus"]).GetValue<long>());

        Assert.Equal("TINYINT", row["ti"].Type);
        Assert.Equal(-5L, Handled(row["ti"]).GetValue<long>());
        Assert.Equal("TINYINT UNSIGNED", row["tu"].Type);
        Assert.Equal(250L, Handled(row["tu"]).GetValue<long>());
        Assert.Equal(true, Unhandled(row["b"]));

        Assert.Equal("DECIMAL", row["d"].Type);
        Assert.Equal("12345678901234567890123456789012345.123456789012345678901234567890", Handled(row["d"]).GetValue<string>());
        Assert.Equal(0.1, Handled(row["f"]).GetValue<double>());
        Assert.Equal(1.5, Unhandled(row["dbl"]));

        Assert.Equal("héllo", Unhandled(row["vc"]));
        Assert.Equal("long text", Unhandled(row["tx"]));
        Assert.Equal("123e4567-e89b-12d3-a456-426614174000", Unhandled(row["ch"]));
        Assert.Equal("b", Unhandled(row["en"]));
        Assert.Equal("x,y", Unhandled(row["st"]));

        var expectedJson = JsonNode.Parse("""{"a":[1,2,{"b":null}]}""");
        if (server.IsMariaDb)
        {
            // MariaDB's JSON is LONGTEXT with a json_valid check; the wire type says text.
            Assert.True(JsonNode.DeepEquals(expectedJson, JsonNode.Parse((string)Unhandled(row["js"])!)));
        }
        else
        {
            Assert.Equal("JSON", row["js"].Type);
            Assert.True(JsonNode.DeepEquals(expectedJson, Handled(row["js"])));
        }

        Assert.Equal("DATETIME", row["dt"].Type);
        Assert.Equal("2024-02-29T13:14:15.123456", Handled(row["dt"]).GetValue<string>());
        Assert.Equal("TIMESTAMP", row["ts"].Type);
        Assert.Equal("2024-01-02T03:04:05", Handled(row["ts"]).GetValue<string>());
        Assert.Equal("DATE", row["da"].Type);
        Assert.Equal("2024-01-02", Handled(row["da"]).GetValue<string>());
        Assert.Equal("TIME", row["tm"].Type);
        Assert.Equal("-838:59:59", Handled(row["tm"]).GetValue<string>());
        Assert.Equal(2024, Convert.ToInt32(Unhandled(row["yr"]), CultureInfo.InvariantCulture));
        Assert.Equal("BIT", row["bt"].Type);
        Assert.Equal(165L, Handled(row["bt"]).GetValue<long>());

        Assert.Equal(new byte[] { 1, 2 }, Unhandled(row["bl"]));
        Assert.Equal(new byte[] { 10, 11 }, Unhandled(row["vb"]));
        Assert.Null(row["nul"].Clr);
        Assert.Null(row["nul"].Json);
    }

    [Fact]
    public async Task Zero_dates_are_read_without_throwing()
    {
        RequireServer();
        var t = Unique("zero");
        await AdminAsync(
            $"CREATE TABLE {t} (dt DATETIME NULL, d DATE NULL)",
            "SET SESSION sql_mode = ''",
            $"INSERT INTO {t} VALUES ('0000-00-00 00:00:00', '0000-00-00')");

        var row = Assert.Single(await QueryReadOnlyAsync($"SELECT dt, d FROM {t}"));
        Assert.Equal("0000-00-00 00:00:00", Handled(row["dt"]).GetValue<string>());
        Assert.Equal("0000-00-00", Handled(row["d"]).GetValue<string>());
    }

    [Fact]
    public async Task Parameters_bind_in_order_and_question_marks_in_literals_stay()
    {
        RequireServer();
        var row = Assert.Single(await QueryReadOnlyAsync(
            "SELECT @p1 AS a, @p2 AS b, @p3 AS c, @p4 AS d, @p5 AS e, @p6 AS f, '?' AS q, 'x??' AS qq",
            null, "it's ? \\ \"quoted\"", 5L, 1.5, 1.25m, true));

        Assert.Null(row["a"].Clr);
        Assert.Null(row["a"].Json);
        Assert.Equal("it's ? \\ \"quoted\"", Unhandled(row["b"]));
        Assert.Equal(5.0, Number(row["c"]));
        Assert.Equal(1.5, Number(row["d"]));
        Assert.Equal(1.25, Number(row["e"]));
        Assert.Equal(1.0, Number(row["f"]));
        Assert.Equal("?", Unhandled(row["q"]));
        Assert.Equal("x??", Unhandled(row["qq"]));
    }

    // ---------------------------------------------------------------- read-only blocking

    [Fact]
    public async Task Read_only_blocks_insert_update_delete()
    {
        RequireServer();
        var t = Unique("ro");
        await AdminAsync($"CREATE TABLE {t} (id INT PRIMARY KEY, v INT)", $"INSERT INTO {t} VALUES (1, 10)");

        string[] writes =
        [
            $"INSERT INTO {t} VALUES (2, 20)",
            $"UPDATE {t} SET v = 11",
            $"DELETE FROM {t}",
            $"REPLACE INTO {t} VALUES (1, 12)",
            $"INSERT INTO {t} SELECT id + 10, v FROM {t}",
        ];
        foreach (var sql in writes)
        {
            var error = await RunReadOnlyAsync(sql);
            Assert.NotNull(error);
            Assert.Equal(ErrorCode.ReadOnlyViolation, error.Code);
            Assert.DoesNotContain(MySqlServerFixture.Password, error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(1L, await CountAsync($"SELECT COUNT(*) FROM {t}"));
        Assert.Equal(1L, await CountAsync($"SELECT COUNT(*) FROM {t} WHERE id = 1 AND v = 10"));
    }

    [Fact]
    public async Task Read_only_blocks_ddl()
    {
        RequireServer();
        var existing = Unique("ddl");
        await AdminAsync($"CREATE TABLE {existing} (id INT PRIMARY KEY)", $"INSERT INTO {existing} VALUES (1)");

        // MySQL's own test suite (read_only_ddl) shows CREATE and ALTER failing with SQLSTATE
        // 25006 under transaction_read_only = 1, also for super users; for the rest, and for
        // MariaDB, the tests require that the statement fails and changes nothing, and log the code.
        var created = Unique("ddl_new");
        var createError = await RunReadOnlyAsync($"CREATE TABLE {created} (id INT)");
        Log($"CREATE TABLE: {createError}");
        Assert.NotNull(createError);
        if (!server.IsMariaDb)
        {
            Assert.Equal(ErrorCode.ReadOnlyViolation, createError.Code);
        }

        Assert.False(await TableExistsAsync(created));

        var alterError = await RunReadOnlyAsync($"ALTER TABLE {existing} ADD COLUMN extra INT");
        Log($"ALTER TABLE: {alterError}");
        Assert.NotNull(alterError);
        if (!server.IsMariaDb)
        {
            Assert.Equal(ErrorCode.ReadOnlyViolation, alterError.Code);
        }

        Assert.Equal(1L, await CountAsync($"SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = 'test' AND TABLE_NAME = '{existing}'"));

        var dropError = await RunReadOnlyAsync($"DROP TABLE {existing}");
        Log($"DROP TABLE: {dropError}");
        Assert.NotNull(dropError);
        Assert.True(await TableExistsAsync(existing));

        var truncateError = await RunReadOnlyAsync($"TRUNCATE TABLE {existing}");
        Log($"TRUNCATE TABLE: {truncateError}");
        Assert.NotNull(truncateError);
        Assert.Equal(1L, await CountAsync($"SELECT COUNT(*) FROM {existing}"));

        var renameError = await RunReadOnlyAsync($"RENAME TABLE {existing} TO {existing}_r");
        Log($"RENAME TABLE: {renameError}");
        Assert.NotNull(renameError);
        Assert.True(await TableExistsAsync(existing));

        var database = Unique("db");
        var databaseError = await RunReadOnlyAsync($"CREATE DATABASE {database}");
        Log($"CREATE DATABASE: {databaseError}");
        Assert.NotNull(databaseError);
        Assert.Equal(0L, await CountAsync($"SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = '{database}'"));
    }

    /// <summary>
    /// Why the driver also sets the session read-only: DDL commits the read-only transaction
    /// implicitly and then runs in the session's default access mode. Matches test 10 of
    /// trans_read_only in the MySQL and MariaDB test suites.
    /// </summary>
    [Fact]
    public async Task Read_only_transaction_alone_does_not_block_ddl()
    {
        RequireServer();
        var t = Unique("gap");
        await AdminAsync($"CREATE TABLE {t} (id INT)");

        await using var connection = new MySqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using (var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, isReadOnly: true, Ct))
        {
            await using var insert = new MySqlCommand($"INSERT INTO {t} VALUES (1)", connection, transaction);
            var insertError = await Record.ExceptionAsync(() => insert.ExecuteNonQueryAsync(Ct));
            Assert.Equal(ErrorCode.ReadOnlyViolation, _driver.TranslateException(insertError!)?.Code);

            await using var drop = new MySqlCommand($"DROP TABLE {t}", connection, transaction);
            await drop.ExecuteNonQueryAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }

        Assert.False(await TableExistsAsync(t));
    }

    /// <summary>
    /// The session setting holds only for one statement per call: a second statement in the
    /// same session can switch it off and run DDL. The next call starts read-only again.
    /// </summary>
    [Fact]
    public async Task Session_read_only_lasts_one_call_and_relies_on_one_statement_per_call()
    {
        RequireServer();
        var flipped = Unique("flip");
        await using (var connection = await OpenAsync(AccessMode.ReadOnly))
        await using (var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct))
        {
            Assert.Null(await TryExecuteAsync(connection, transaction, "SET SESSION TRANSACTION READ WRITE"));
            Assert.Null(await TryExecuteAsync(connection, transaction, $"CREATE TABLE {flipped} (id INT)"));
            await transaction.RollbackAsync(Ct);
        }

        Assert.True(await TableExistsAsync(flipped));

        var next = Unique("flip_next");
        Assert.NotNull(await RunReadOnlyAsync($"CREATE TABLE {next} (id INT)"));
        Assert.False(await TableExistsAsync(next));
    }

    /// <summary>
    /// The server runs the content of /*! */ comments as part of the statement, so the SQL
    /// that runs is not what a lexer reading the comment as a comment (or a person reading an
    /// approval prompt) sees. Measured in CI on MySQL 8.4, MariaDB 10.6 and 11.4: a ';' inside
    /// such a comment does not start a second statement (the server reports a syntax error),
    /// so the driver's rejection is a precaution, not the only thing stopping a second statement.
    /// </summary>
    [Fact]
    public async Task Executable_comments_are_rejected_by_the_driver()
    {
        RequireServer();
        const string smuggled = "SELECT 1 /*!; SET @lm_smuggled = 7; SELECT /* */ 2";

        await using (var connection = new MySqlConnection(server.AdminConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using (var command = new MySqlCommand(smuggled, connection))
            {
                await Assert.ThrowsAsync<MySqlException>(async () =>
                {
                    await using var reader = await command.ExecuteReaderAsync(Ct);
                    while (await reader.NextResultAsync(Ct))
                    {
                    }
                });
            }

            await using var check = new MySqlCommand("SELECT @lm_smuggled", connection);
            Assert.True(await check.ExecuteScalarAsync(Ct) is null or DBNull, "The second statement must not have run.");
        }

        await using var driverConnection = await OpenAsync(AccessMode.ReadOnly);
        await using var driverCommand = driverConnection.CreateCommand();
        driverCommand.CommandText = smuggled;
        Assert.Equal(ErrorCode.Usage, Assert.Throws<LocalMcpException>(() => _driver.BindParameters(driverCommand, [])).Code);
    }

    [Fact]
    public async Task Read_only_blocks_writes_inside_stored_procedures()
    {
        RequireServer();
        var t = Unique("proc_t");
        var proc = Unique("proc");
        await AdminAsync(
            $"CREATE TABLE {t} (id INT)",
            $"CREATE PROCEDURE {proc}() BEGIN INSERT INTO {t} VALUES (1); END");

        var error = await RunReadOnlyAsync($"CALL {proc}()");
        Assert.Equal(ErrorCode.ReadOnlyViolation, error?.Code);
        Assert.Equal(0L, await CountAsync($"SELECT COUNT(*) FROM {t}"));
    }

    // ---------------------------------------------------------------- side-effect study

    [Fact]
    public async Task Side_effect_temporary_tables_do_not_outlive_the_call()
    {
        RequireServer();
        var t = Unique("tmp");
        await using (var connection = await OpenAsync(AccessMode.ReadOnly))
        await using (var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct))
        {
            var create = await TryExecuteAsync(connection, transaction, $"CREATE TEMPORARY TABLE {t} (a INT)");
            Log($"CREATE TEMPORARY TABLE in a read-only call: {(create is null ? "allowed" : create.ToString())}");
            if (create is null)
            {
                var insert = await TryExecuteAsync(connection, transaction, $"INSERT INTO {t} VALUES (1)");
                Log($"INSERT into the temporary table: {(insert is null ? "allowed" : insert.ToString())}");
            }

            await transaction.RollbackAsync(Ct);
        }

        // The next call gets a reset (or new) connection: the temporary table is gone.
        var next = await RunReadOnlyAsync($"SELECT * FROM {t}");
        Assert.Equal(ErrorCode.QueryError, next?.Code);
    }

    [Fact]
    public async Task Side_effect_user_variables_are_allowed_and_reset_between_calls()
    {
        RequireServer();
        await using (var connection = await OpenAsync(AccessMode.ReadOnly))
        await using (var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct))
        {
            Assert.Null(await TryExecuteAsync(connection, transaction, "SET @lm_var := 42"));
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT @lm_var";
            Assert.Equal(42L, Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
            await transaction.RollbackAsync(Ct);
        }

        var row = Assert.Single(await QueryReadOnlyAsync("SELECT @lm_var AS v"));
        Assert.Null(row["v"].Clr);
    }

    [Fact]
    public async Task Side_effect_get_lock_is_allowed_and_released_after_the_call()
    {
        RequireServer();
        var name = Unique("lock");
        await using (var connection = await OpenAsync(AccessMode.ReadOnly))
        await using (var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT GET_LOCK('{name}', 0)";
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
            Assert.NotNull(await AdminScalarAsync($"SELECT IS_USED_LOCK('{name}')"));
            await transaction.RollbackAsync(Ct);
            Assert.NotNull(await AdminScalarAsync($"SELECT IS_USED_LOCK('{name}')"));
        }

        async Task<bool> IsFree() => Convert.ToInt64(await AdminScalarAsync($"SELECT IS_FREE_LOCK('{name}')"), CultureInfo.InvariantCulture) == 1;

        var released = await WaitUntilAsync(IsFree, TimeSpan.FromSeconds(10));
        Log(released ? "GET_LOCK released when the connection went back to the pool" : "GET_LOCK still held by the idle pooled connection");
        if (!released)
        {
            await MySqlConnection.ClearAllPoolsAsync(Ct);
            released = await WaitUntilAsync(IsFree, TimeSpan.FromSeconds(10));
            Log($"after clearing the pool: released={released}");
        }

        Assert.True(released);
    }

    [Fact]
    public async Task Side_effect_select_into_outfile_and_load_file_are_not_blocked()
    {
        RequireServer();
        var privilege = await AdminScalarAsync("SELECT @@GLOBAL.secure_file_priv");
        if (privilege is null)
        {
            Assert.Skip("secure_file_priv is NULL on this server: file import and export are disabled.");
        }

        var directory = Convert.ToString(privilege, CultureInfo.InvariantCulture) is { Length: > 0 } d ? d.TrimEnd('/') + "/" : "/tmp/";
        var path = directory + Unique("outfile") + ".txt";
        Log($"secure_file_priv='{privilege}', writing {path}");

        Assert.Null(await RunReadOnlyAsync($"SELECT 'local-mcp side effect' INTO OUTFILE '{path}'"));

        var row = Assert.Single(await QueryReadOnlyAsync($"SELECT LOAD_FILE('{path}') AS f"));
        var bytes = Assert.IsType<byte[]>(row["f"].Clr);
        Assert.Contains("local-mcp side effect", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Side_effect_set_global_is_not_blocked()
    {
        RequireServer();
        var before = Convert.ToInt64(await AdminScalarAsync("SELECT @@GLOBAL.max_connections"), CultureInfo.InvariantCulture);
        try
        {
            Assert.Null(await RunReadOnlyAsync($"SET GLOBAL max_connections = {before + 1}"));
            Assert.Equal(before + 1, Convert.ToInt64(await AdminScalarAsync("SELECT @@GLOBAL.max_connections"), CultureInfo.InvariantCulture));
        }
        finally
        {
            await AdminAsync($"SET GLOBAL max_connections = {before}");
        }
    }

    [Fact]
    public async Task Side_effect_account_management_is_blocked()
    {
        RequireServer();
        var user = Unique("u");
        var error = await RunReadOnlyAsync($"CREATE USER '{user}'@'%' IDENTIFIED BY 'Pw-{Guid.NewGuid():N}'");
        Log($"CREATE USER: {error}");
        Assert.NotNull(error);
        Assert.Equal(0L, await CountAsync($"SELECT COUNT(*) FROM mysql.user WHERE User = '{user}'"));
    }

    [Fact]
    public async Task Side_effect_mariadb_sequences()
    {
        RequireServer();
        if (!server.IsMariaDb)
        {
            Assert.Skip("MySQL has no sequences; AUTO_INCREMENT only moves on INSERT, which read-only mode blocks.");
        }

        var sequence = Unique("seq");
        await AdminAsync($"CREATE SEQUENCE {sequence}");

        var error = await RunReadOnlyAsync($"SELECT NEXTVAL({sequence})");
        var next = Convert.ToInt64(await AdminScalarAsync($"SELECT NEXTVAL({sequence})"), CultureInfo.InvariantCulture);
        Log($"NEXTVAL in a read-only call: {(error is null ? "allowed" : error.ToString())}; next value afterwards: {next}");

        if (error is null)
        {
            // Allowed: the sequence moved on for good, as nextval() does in PostgreSQL.
            Assert.True(next > 1);
        }
        else
        {
            Assert.Equal(ErrorCode.ReadOnlyViolation, error.Code);
            Assert.Equal(1L, next);
        }
    }

    // ---------------------------------------------------------------- introspection

    [Fact]
    public async Task Introspection_lists_and_describes_tables()
    {
        RequireServer();
        var parent = Unique("parent");
        var child = Unique("child");
        var view = Unique("view");
        await AdminAsync(
            $"CREATE TABLE {parent} (id INT NOT NULL PRIMARY KEY)",
            $"""
            CREATE TABLE {child} (
              id INT NOT NULL, parent_id INT NULL, a VARCHAR(10) NOT NULL DEFAULT 'x', n INT NULL,
              PRIMARY KEY (id), UNIQUE KEY uq_a (a), KEY ix_parent_n (parent_id, n),
              CONSTRAINT fk_{child} FOREIGN KEY (parent_id) REFERENCES {parent} (id))
            """,
            $"CREATE VIEW {view} AS SELECT id FROM {child}",
            "CREATE DATABASE IF NOT EXISTS `we.ird`",
            "CREATE TABLE IF NOT EXISTS `we.ird`.`t.1` (`k``ey` INT PRIMARY KEY)");

        await using var connection = await OpenAsync(AccessMode.ReadOnly);

        var tables = await _driver.ListTablesAsync(connection, null, Ct);
        Assert.Contains(new TableInfo("test", parent, TableKind.Table), tables);
        Assert.Contains(new TableInfo("test", child, TableKind.Table), tables);
        Assert.Contains(new TableInfo("test", view, TableKind.View), tables);
        Assert.Equal(tables, await _driver.ListTablesAsync(connection, "test", Ct));
        Assert.Equal(tables, await _driver.ListTablesAsync(connection, "`test`", Ct));
        Assert.Equal([new TableInfo("we.ird", "t.1", TableKind.Table)], await _driver.ListTablesAsync(connection, "`we.ird`", Ct));
        Assert.Empty(await _driver.ListTablesAsync(connection, "no_such_db", Ct));

        var description = await _driver.DescribeTableAsync(connection, child, Ct);
        Assert.NotNull(description);
        Assert.Equal("test", description.Schema);
        Assert.Equal(child, description.Name);
        Assert.Equal(TableKind.Table, description.Kind);
        Assert.Equal(["id", "parent_id", "a", "n"], description.Columns.Select(c => c.Name));

        var id = description.Columns[0];
        Assert.StartsWith("INT", id.Type, StringComparison.Ordinal);
        Assert.False(id.Nullable);
        Assert.Null(id.Default);

        var a = description.Columns[2];
        Assert.Equal("VARCHAR(10)", a.Type);
        Assert.False(a.Nullable);
        Assert.Equal("x", a.Default?.Trim('\''));

        var n = description.Columns[3];
        Assert.True(n.Nullable);
        Assert.Null(n.Default);

        Assert.Equal(["id"], description.PrimaryKey);

        var fk = Assert.Single(description.ForeignKeys);
        Assert.Equal($"fk_{child}", fk.Name);
        Assert.Equal(["parent_id"], fk.Columns);
        Assert.Equal("test", fk.ReferencedSchema);
        Assert.Equal(parent, fk.ReferencedTable);
        Assert.Equal(["id"], fk.ReferencedColumns);

        Assert.Equal("PRIMARY", description.Indexes[0].Name);
        Assert.True(description.Indexes[0].Unique);
        Assert.Contains(description.Indexes, i => i.Name == "uq_a" && i.Unique && i.Columns.SequenceEqual(["a"]));
        Assert.Contains(description.Indexes, i => i.Name == "ix_parent_n" && !i.Unique && i.Columns.SequenceEqual(["parent_id", "n"]));

        Assert.Equivalent(description, await _driver.DescribeTableAsync(connection, $"test.{child}", Ct), strict: true);
        Assert.Equivalent(description, await _driver.DescribeTableAsync(connection, $"`test`.`{child}`", Ct), strict: true);

        var viewDescription = await _driver.DescribeTableAsync(connection, view, Ct);
        Assert.Equal(TableKind.View, viewDescription?.Kind);
        Assert.Equal(["id"], viewDescription!.Columns.Select(c => c.Name));

        var weird = await _driver.DescribeTableAsync(connection, "`we.ird`.`t.1`", Ct);
        Assert.Equal("we.ird", weird?.Schema);
        Assert.Equal(["k`ey"], weird!.PrimaryKey);
    }

    [Fact]
    public async Task Introspection_returns_null_for_missing_tables()
    {
        RequireServer();
        await using var connection = await OpenAsync(AccessMode.ReadOnly);
        Assert.Null(await _driver.DescribeTableAsync(connection, "no_such_table", Ct));
        Assert.Null(await _driver.DescribeTableAsync(connection, "no_such_db.no_such_table", Ct));
        Assert.Null(await _driver.DescribeTableAsync(connection, "`test`.`nope`", Ct));
    }

    // ---------------------------------------------------------------- exec, errors

    [Fact]
    public async Task Exec_commits_and_a_read_only_call_does_not_leave_the_pool_read_only()
    {
        RequireServer();

        // A read-only call first, so the pool holds a connection whose session was read-only.
        Assert.Null(await RunReadOnlyAsync("SELECT 1"));

        var t = Unique("exec");
        await ExecAsync($"CREATE TABLE {t} (id INT PRIMARY KEY, name VARCHAR(20))");
        Assert.Equal(2, await ExecAsync($"INSERT INTO {t} VALUES (@p1, @p2), (@p3, @p4)", 1L, "a", 2L, "b?"));
        Assert.Equal(1, await ExecAsync($"UPDATE {t} SET name = @p1 WHERE id = @p2", "c", 1L));
        Assert.Equal(2L, await CountAsync($"SELECT COUNT(*) FROM {t}"));

        var rows = await QueryReadOnlyAsync($"SELECT name FROM {t} ORDER BY id");
        Assert.Equal(["c", "b?"], rows.Select(r => (string)r["name"].Clr!));

        // And a read-only call after a read-write one is read-only again.
        Assert.Equal(ErrorCode.ReadOnlyViolation, (await RunReadOnlyAsync($"DELETE FROM {t}"))?.Code);
    }

    /// <summary>A statement the server interrupts with an error ("Query execution was interrupted").</summary>
    [Fact]
    public async Task Command_timeout_is_timeout()
    {
        RequireServer();
        await using var connection = await OpenAsync(AccessMode.ReadOnly);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM information_schema.COLUMNS a CROSS JOIN information_schema.COLUMNS b CROSS JOIN information_schema.COLUMNS c";
        command.CommandTimeout = 1;
        var ex = await Record.ExceptionAsync(() => command.ExecuteScalarAsync(Ct));
        Assert.NotNull(ex);
        Assert.Equal(ErrorCode.Timeout, _driver.TranslateException(ex)?.Code);
    }

    /// <summary>
    /// SLEEP() and BENCHMARK() end with a normal result when the server interrupts them (seen
    /// in CI on MySQL 8.4 and MariaDB), so only the query pipeline can tell it was a timeout.
    /// </summary>
    [Fact]
    public async Task Pipeline_reports_a_timeout_even_when_the_server_returns_a_result()
    {
        RequireServer();
        var profile = Profile; // one instance: the secret is stored under its Id
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.Id, MySqlServerFixture.Password, Ct);
        using var pause = new LocalMcp.Core.Runtime.PauseState();
        var runner = new LocalMcp.Core.Data.QueryRunner(
            new InMemoryProfileStore(profile), secrets, [_driver], new LocalMcp.Core.Sql.SqlPreparer(), pause, TimeProvider.System);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runner.QueryAsync(
            new StatementRequest(profile.Name, "SELECT SLEEP(10) AS s", [], new RequestedLimits(Timeout: TimeSpan.FromSeconds(1))),
            Ct));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
    }

    [Fact]
    public async Task Syntax_errors_are_query_errors()
    {
        RequireServer();
        var error = await RunReadOnlyAsync("SELEC 1");
        Assert.Equal(ErrorCode.QueryError, error?.Code);
        Assert.Contains("1064", error!.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Cell(string Type, bool IsHandled, JsonNode? Json, object? Clr);

    private void RequireServer()
    {
        if (server.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }
    }

    private static string Unique(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..10];

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static JsonNode Handled(Cell cell)
    {
        Assert.True(cell.IsHandled, $"Expected the driver to map the {cell.Type} value itself.");
        return cell.Json!;
    }

    private static object? Unhandled(Cell cell)
    {
        Assert.False(cell.IsHandled, $"Expected the driver to leave the {cell.Type} value to the pipeline.");
        return cell.Clr;
    }

    private static double Number(Cell cell) => cell switch
    {
        { IsHandled: true, Json: JsonValue v } when v.TryGetValue<string>(out var s) => double.Parse(s, CultureInfo.InvariantCulture),
        { IsHandled: true, Json: JsonValue v } => v.GetValue<double>(),
        _ => Convert.ToDouble(cell.Clr, CultureInfo.InvariantCulture),
    };

    private Task<DbConnection> OpenAsync(AccessMode mode) => _driver.OpenAsync(Profile, MySqlServerFixture.Password, mode, Ct);

    /// <summary>One statement the way db_query runs it: read-only session and transaction, rolled back.</summary>
    private async Task<LocalMcpException?> RunReadOnlyAsync(string sql)
    {
        await using var connection = await OpenAsync(AccessMode.ReadOnly);
        await using var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct);
        var error = await TryExecuteAsync(connection, transaction, sql);
        await transaction.RollbackAsync(Ct);
        return error;
    }

    private async Task<LocalMcpException?> TryExecuteAsync(DbConnection connection, DbTransaction transaction, string sql)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Ct);
            return null;
        }
        catch (Exception ex) when (_driver.TranslateException(ex) is { } translated)
        {
            return translated;
        }
    }

    /// <summary>Rows the way the pipeline reads them: the driver's hook first, the CLR value otherwise.</summary>
    private async Task<List<Dictionary<string, Cell>>> QueryReadOnlyAsync(string sql, params object?[] parameters)
    {
        await using var connection = await OpenAsync(AccessMode.ReadOnly);
        await using var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadOnly, Ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        _driver.BindParameters(command, parameters);

        var rows = new List<Dictionary<string, Cell>>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                var row = new Dictionary<string, Cell>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var type = _driver.GetColumnTypeName(reader, i);
                    if (await reader.IsDBNullAsync(i, Ct))
                    {
                        row[reader.GetName(i)] = new Cell(type, false, null, null);
                        continue;
                    }

                    var handled = _driver.TryReadValue(reader, i, out var json);
                    row[reader.GetName(i)] = new Cell(type, handled, json, handled ? null : reader.GetValue(i));
                }

                rows.Add(row);
            }
        }

        await transaction.RollbackAsync(Ct);
        return rows;
    }

    /// <summary>One statement the way db_exec runs it: read-write session and transaction, committed.</summary>
    private async Task<int> ExecAsync(string sql, params object?[] parameters)
    {
        await using var connection = await OpenAsync(AccessMode.ReadWrite);
        await using var transaction = await _driver.BeginTransactionAsync(connection, AccessMode.ReadWrite, Ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        _driver.BindParameters(command, parameters);
        var affected = await command.ExecuteNonQueryAsync(Ct);
        await transaction.CommitAsync(Ct);
        return affected;
    }

    private async Task AdminAsync(params string[] statements)
    {
        await using var connection = new MySqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(Ct);
        foreach (var sql in statements)
        {
            await using var command = new MySqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    private async Task<object?> AdminScalarAsync(string sql)
    {
        await using var connection = new MySqlConnection(server.AdminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new MySqlCommand(sql, connection);
        var value = await command.ExecuteScalarAsync(Ct);
        return value is DBNull ? null : value;
    }

    private async Task<long> CountAsync(string sql) =>
        Convert.ToInt64(await AdminScalarAsync(sql), CultureInfo.InvariantCulture);

    private async Task<bool> TableExistsAsync(string table) =>
        await CountAsync($"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = 'test' AND TABLE_NAME = '{table}'") == 1;

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (await condition())
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), Ct);
        }
    }
}
