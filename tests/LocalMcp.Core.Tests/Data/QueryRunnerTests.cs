using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Data;

public sealed class QueryRunnerTests
{
    /// <summary>Never finishes on its own; only an interrupt stops it.</summary>
    private const string EndlessQuery = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c";

    private const string TenRows = "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT); " +
        "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 10) INSERT INTO t SELECT x, 'row ' || x FROM c;";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Query_returns_columns_rows_and_elapsed_time()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db);

        var result = await fixture.QueryAsync("SELECT id, name FROM t WHERE id <= ? ORDER BY id", 2L);

        Assert.Equal([new ColumnInfo("id", "INTEGER"), new ColumnInfo("name", "TEXT")], result.Columns);
        Assert.Equal(2, result.RowCount);
        Assert.False(result.Truncated);
        Assert.Equal("{\"id\":1,\"name\":\"row 1\"}", result.Rows[0].ToJsonString());
        Assert.True(result.ElapsedMs >= 0);
    }

    [Fact]
    public async Task Max_rows_truncates()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db);

        var result = await fixture.QueryAsync("SELECT id FROM t ORDER BY id", new RequestedLimits(MaxRows: 3));

        Assert.Equal(3, result.RowCount);
        Assert.True(result.Truncated);
        Assert.Equal([1L, 2L, 3L], result.Rows.Select(r => r["id"]!.GetValue<long>()));
    }

    [Fact]
    public async Task Exactly_max_rows_is_not_truncated()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db);

        var result = await fixture.QueryAsync("SELECT id FROM t", new RequestedLimits(MaxRows: 10));

        Assert.Equal(10, result.RowCount);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Request_cannot_raise_the_profile_ceiling()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db, ceiling: QueryLimits.Default with { MaxRows = 4 });

        var result = await fixture.QueryAsync("SELECT id FROM t", new RequestedLimits(MaxRows: 100));

        Assert.Equal(4, result.RowCount);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task Max_bytes_truncates_and_the_result_stays_within_the_limit()
    {
        using var db = new TempSqliteDatabase(
            "CREATE TABLE t (id INTEGER, body TEXT); " +
            "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 50) INSERT INTO t SELECT x, printf('%.100c', 'x') FROM c;");
        using var fixture = new RunnerFixture(db);

        const long maxBytes = 1000;
        var result = await fixture.QueryAsync("SELECT id, body FROM t ORDER BY id", new RequestedLimits(MaxBytes: maxBytes));

        Assert.True(result.Truncated);
        Assert.InRange(result.RowCount, 1, 49);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result, ResultJson.Options);
        Assert.True(bytes.Length <= maxBytes, $"Serialized size {bytes.Length} exceeds {maxBytes}.");

        // Valid JSON with the SPEC 6 shape.
        using var document = JsonDocument.Parse(bytes);
        Assert.Equal(result.RowCount, document.RootElement.GetProperty("rows").GetArrayLength());
        Assert.True(document.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(result.RowCount, document.RootElement.GetProperty("row_count").GetInt32());
        Assert.True(document.RootElement.TryGetProperty("elapsed_ms", out _));

        // One more row would not have fitted.
        var oneMore = await fixture.QueryAsync($"SELECT id, body FROM t ORDER BY id LIMIT {result.RowCount + 1}", new RequestedLimits(MaxBytes: 1_000_000));
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(oneMore, ResultJson.Options).Length > maxBytes - 40);
    }

    [Fact]
    public async Task A_row_larger_than_max_bytes_gives_an_empty_truncated_result()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var result = await fixture.QueryAsync("SELECT printf('%.500c', 'x') AS body", new RequestedLimits(MaxBytes: 200));

        Assert.Empty(result.Rows);
        Assert.True(result.Truncated);
        Assert.Single(result.Columns);
    }

    [Fact]
    public async Task Duplicate_column_names_get_suffixes()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var result = await fixture.QueryAsync("SELECT 1 AS id, 2 AS id, 3 AS id");

        Assert.Equal(["id", "id_2", "id_3"], result.Columns.Select(c => c.Name));
        Assert.Equal("{\"id\":1,\"id_2\":2,\"id_3\":3}", result.Rows[0].ToJsonString());
    }

    [Fact]
    public void Suffixes_skip_names_that_already_exist()
    {
        Assert.Equal(["a", "a_3", "a_2", "a_4"], ColumnNames.MakeUnique(["a", "a", "a_2", "a"]));
    }

    [Fact]
    public async Task Timeout_interrupts_the_statement()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Task.Run(
            () => fixture.QueryAsync(EndlessQuery, new RequestedLimits(Timeout: TimeSpan.FromMilliseconds(300))),
            Ct));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
    }

    [Fact]
    public async Task Caller_cancellation_surfaces_as_operation_canceled()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(
            () => fixture.Runner.QueryAsync(new StatementRequest("local", EndlessQuery, []), cts.Token),
            Ct));
    }

    [Fact]
    public async Task Pausing_cancels_a_running_statement()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var running = Task.Run(() => fixture.QueryAsync(EndlessQuery), Ct);
        await Task.Delay(300, Ct);
        fixture.Pause.Pause();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => running);
        Assert.Equal(ErrorCode.Paused, ex.Code);
    }

    [Fact]
    public async Task A_paused_server_does_not_start_statements()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);
        fixture.Pause.Pause();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync("SELECT 1"));
        Assert.Equal(ErrorCode.Paused, ex.Code);
    }

    [Fact]
    public async Task Write_through_the_read_only_path_is_a_read_only_violation()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db, WriteMode.Allow);

        var insert = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync("INSERT INTO t VALUES (100, 'x')"));
        var temp = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync("CREATE TEMP TABLE scratch (x)"));
        var drop = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync("DROP TABLE t"));

        Assert.Equal(ErrorCode.ReadOnlyViolation, insert.Code);
        Assert.Equal(ErrorCode.ReadOnlyViolation, temp.Code);
        Assert.Equal(ErrorCode.ReadOnlyViolation, drop.Code);
        Assert.Equal(10L, db.Scalar("SELECT count(*) FROM t"));
    }

    [Theory]
    [InlineData("VACUUM INTO '{0}'")]
    [InlineData("ATTACH DATABASE '{0}' AS other")]
    public async Task Read_only_path_cannot_create_files(string template)
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db, WriteMode.Allow);
        var target = db.Path + ".copy";

        await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, target)));

        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Empty_result_still_has_columns_and_types()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db);

        var result = await fixture.QueryAsync("SELECT id, name, id + 1 AS next FROM t WHERE id < 0");

        Assert.Empty(result.Rows);
        Assert.False(result.Truncated);
        Assert.Equal(["id", "name", "next"], result.Columns.Select(c => c.Name));
        Assert.Equal("INTEGER", result.Columns[0].Type);
        Assert.Equal("TEXT", result.Columns[1].Type);
    }

    [Fact]
    public async Task Exec_fails_when_the_profile_never_writes()
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db, WriteMode.Never);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.ExecAsync("DELETE FROM t"));

        Assert.Equal(ErrorCode.WriteNotAllowed, ex.Code);
        Assert.Equal(10L, db.Scalar("SELECT count(*) FROM t"));
    }

    [Theory]
    [InlineData(WriteMode.Ask)]
    [InlineData(WriteMode.Allow)]
    public async Task Exec_commits(WriteMode mode)
    {
        using var db = new TempSqliteDatabase(TenRows);
        using var fixture = new RunnerFixture(db, mode);

        var result = await fixture.ExecAsync("UPDATE t SET name = ? WHERE id <= ?", "changed", 3L);

        Assert.Equal(3, result.RowsAffected);
        Assert.Equal(3L, db.Scalar("SELECT count(*) FROM t WHERE name = 'changed'"));
    }

    [Fact]
    public async Task Failed_exec_does_not_commit()
    {
        using var db = new TempSqliteDatabase("CREATE TABLE t (id INTEGER PRIMARY KEY); INSERT INTO t VALUES (1);");
        using var fixture = new RunnerFixture(db, WriteMode.Allow);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.ExecAsync("INSERT INTO t VALUES (2), (1)"));

        Assert.Equal(ErrorCode.QueryError, ex.Code);
        Assert.Equal(1L, db.Scalar("SELECT count(*) FROM t"));
    }

    [Fact]
    public async Task Exec_times_out()
    {
        using var db = new TempSqliteDatabase("CREATE TABLE t (x INTEGER);");
        using var fixture = new RunnerFixture(db, WriteMode.Allow);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => Task.Run(
            () => fixture.Runner.ExecAsync(
                new StatementRequest("local", "INSERT INTO t " + EndlessQuery, [], new RequestedLimits(Timeout: TimeSpan.FromMilliseconds(300))),
                Ct),
            Ct));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.Equal(0L, db.Scalar("SELECT count(*) FROM t"));
    }

    [Fact]
    public async Task Unknown_and_disabled_profiles_are_unknown()
    {
        using var db = new TempSqliteDatabase();
        using var disabled = new RunnerFixture(db, enabled: false);

        var missing = await Assert.ThrowsAsync<LocalMcpException>(
            () => disabled.Runner.QueryAsync(new StatementRequest("nope", "SELECT 1", []), Ct));
        var off = await Assert.ThrowsAsync<LocalMcpException>(() => disabled.QueryAsync("SELECT 1"));
        var tables = await Assert.ThrowsAsync<LocalMcpException>(() => disabled.Runner.ListTablesAsync("local", null, Ct));

        Assert.Equal(ErrorCode.UnknownProfile, missing.Code);
        Assert.Equal(ErrorCode.UnknownProfile, off.Code);
        Assert.Equal(ErrorCode.UnknownProfile, tables.Code);
    }

    [Fact]
    public async Task Profile_names_are_case_insensitive()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var result = await fixture.Runner.QueryAsync(new StatementRequest("LOCAL", "SELECT 1 AS one", []), Ct);

        Assert.Equal(1, result.RowCount);
    }

    [Theory]
    [InlineData("SELECT ?, ?", 1)]
    [InlineData("SELECT 1", 1)]
    [InlineData("SELECT ?", 0)]
    public async Task Parameter_count_mismatch_is_usage(string sql, int given)
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync(sql, Enumerable.Repeat<object?>(1L, given).ToArray()));

        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public async Task Unsupported_parameter_type_is_usage()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync("SELECT ?", DateTime.UtcNow));

        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public async Task Database_errors_are_query_errors_with_the_message()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.QueryAsync("SELECT * FROM missing_table"));

        Assert.Equal(ErrorCode.QueryError, ex.Code);
        Assert.Contains("no such table", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_database_file_is_connection_failed()
    {
        var path = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N") + ".db");
        var profile = TestProfiles.Sqlite("gone", path);
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), new InMemorySecretStore(), [new SqliteDriver()], new FakeSqlPreparer(), pause, TimeProvider.System);

        var query = await Assert.ThrowsAsync<LocalMcpException>(() => runner.QueryAsync(new StatementRequest("gone", "SELECT 1", []), Ct));

        Assert.Equal(ErrorCode.ConnectionFailed, query.Code);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Exec_never_creates_a_missing_database_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N") + ".db");
        var profile = TestProfiles.Sqlite("gone", path, WriteMode.Allow);
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), new InMemorySecretStore(), [new SqliteDriver()], new FakeSqlPreparer(), pause, TimeProvider.System);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(
            () => runner.ExecAsync(new StatementRequest("gone", "CREATE TABLE x (a)", []), Ct));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("Data Source=relative.db")]
    [InlineData("Data Source=file:test.db?mode=rwc")]
    [InlineData("Data Source=")]
    public async Task Relative_paths_are_usage_errors(string connectionString)
    {
        var profile = TestProfiles.Sqlite("rel") with { ConnectionString = connectionString };
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), new InMemorySecretStore(), [new SqliteDriver()], new FakeSqlPreparer(), pause, TimeProvider.System);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runner.QueryAsync(new StatementRequest("rel", "SELECT 1", []), Ct));

        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Fact]
    public async Task Missing_driver_is_connection_failed()
    {
        var profile = TestProfiles.Sqlite() with { Kind = DatabaseKind.PostgreSql, ConnectionString = "Host=localhost" };
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), new InMemorySecretStore(), [new SqliteDriver()], new FakeSqlPreparer(), pause, TimeProvider.System);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runner.QueryAsync(new StatementRequest("local", "SELECT 1", []), Ct));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
    }

    [Fact]
    public async Task Test_connection_ignores_enabled_for_agents_and_reports_failures()
    {
        using var db = new TempSqliteDatabase();
        using var fixture = new RunnerFixture(db, enabled: false);

        await fixture.Runner.TestConnectionAsync(fixture.Profile, secret: null, Ct);

        var missing = fixture.Profile with { ConnectionString = "Data Source=" + db.Path + ".missing" };
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runner.TestConnectionAsync(missing, secret: null, Ct));
        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
    }

    [Fact]
    public async Task Elapsed_time_comes_from_the_time_provider()
    {
        using var db = new TempSqliteDatabase();
        var time = new SteppingTimeProvider(TimeSpan.FromMilliseconds(250));
        var profile = TestProfiles.Sqlite("local", db.Path);
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), new InMemorySecretStore(), [new SqliteDriver()], new FakeSqlPreparer(), pause, time);

        var result = await runner.QueryAsync(new StatementRequest("local", "SELECT 1", []), Ct);

        Assert.Equal(250, result.ElapsedMs);
    }

    [Fact]
    public async Task Every_call_opens_with_both_stored_secrets()
    {
        using var db = new TempSqliteDatabase("CREATE TABLE t (a INTEGER)");
        var profile = TestProfiles.Sqlite("local", db.Path, WriteMode.Allow);
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.Id, SecretKind.Password, "db-pass", Ct);
        await secrets.SetAsync(profile.Id, SecretKind.ClientKeyPassword, "key-pass", Ct);
        var driver = new SecretsRecordingDriver(new SqliteDriver());
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), secrets, [driver], new FakeSqlPreparer(), pause, TimeProvider.System);

        await runner.QueryAsync(new StatementRequest("local", "SELECT 1", []), Ct);
        await runner.ExecAsync(new StatementRequest("local", "INSERT INTO t VALUES (1)", []), Ct);
        await runner.ListTablesAsync("local", null, Ct);
        await runner.DescribeAsync("local", "t", Ct);
        await runner.SchemaAsync("local", null, null, Ct);
        await runner.StreamAsync(new StreamRequest("local", "SELECT a FROM t", []), (_, _) => Task.FromResult(0), Ct);

        Assert.Equal(6, driver.Opened.Length);
        Assert.All(driver.Opened, s => Assert.Equal(new ProfileSecrets("db-pass", "key-pass"), s));
    }

    [Fact]
    public async Task A_profile_without_a_client_key_password_opens_with_the_password_only()
    {
        using var db = new TempSqliteDatabase();
        var profile = TestProfiles.Sqlite("local", db.Path);
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.Id, "db-pass", Ct);
        var driver = new SecretsRecordingDriver(new SqliteDriver());
        using var pause = new PauseState();
        var runner = new QueryRunner(new InMemoryProfileStore(profile), secrets, [driver], new FakeSqlPreparer(), pause, TimeProvider.System);

        await runner.QueryAsync(new StatementRequest("local", "SELECT 1", []), Ct);

        Assert.Equal(new ProfileSecrets("db-pass", null), Assert.Single(driver.Opened));
    }

    [Fact]
    public async Task Test_connection_passes_the_given_secrets_to_the_driver()
    {
        using var db = new TempSqliteDatabase();
        var profile = TestProfiles.Sqlite("draft", db.Path);
        var driver = new SecretsRecordingDriver(new SqliteDriver());
        using var pause = new PauseState();
        IQueryRunner runner = new QueryRunner(new InMemoryProfileStore(), new InMemorySecretStore(), [driver], new FakeSqlPreparer(), pause, TimeProvider.System);

        await runner.TestConnectionAsync(profile, new ProfileSecrets("typed", "typed-key"), Ct);
        await runner.TestConnectionAsync(profile, secret: "only-password", Ct);

        Assert.Equal([new ProfileSecrets("typed", "typed-key"), new ProfileSecrets("only-password")], driver.Opened);
    }

    /// <summary>
    /// Delegates to a real driver and records the secrets the pipeline opens with. The
    /// password-only overload fails: the pipeline must always pass every secret.
    /// </summary>
    private sealed class SecretsRecordingDriver(IDatabaseDriver inner) : IDatabaseDriver
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<ProfileSecrets> _opened = new();

        public ProfileSecrets[] Opened => _opened.ToArray();

        public DatabaseKind Kind => inner.Kind;

        public SqlDialect Dialect => inner.Dialect;

        public Task<System.Data.Common.DbConnection> OpenAsync(Profile profile, string? secret, AccessMode mode, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The pipeline used the password-only overload.");

        public Task<System.Data.Common.DbConnection> OpenAsync(Profile profile, ProfileSecrets secrets, AccessMode mode, CancellationToken cancellationToken)
        {
            _opened.Enqueue(secrets);

            // SQLite without encryption support rejects a password; the secrets are only recorded.
            return inner.OpenAsync(profile, secret: null, mode, cancellationToken);
        }

        public Task<System.Data.Common.DbTransaction> BeginTransactionAsync(System.Data.Common.DbConnection connection, AccessMode mode, CancellationToken cancellationToken) =>
            inner.BeginTransactionAsync(connection, mode, cancellationToken);

        public void BindParameters(System.Data.Common.DbCommand command, IReadOnlyList<object?> parameters) =>
            inner.BindParameters(command, parameters);

        public string GetColumnTypeName(System.Data.Common.DbDataReader reader, int ordinal) => inner.GetColumnTypeName(reader, ordinal);

        public bool TryReadValue(System.Data.Common.DbDataReader reader, int ordinal, out System.Text.Json.Nodes.JsonNode? value) =>
            inner.TryReadValue(reader, ordinal, out value);

        public Task<IReadOnlyList<TableInfo>> ListTablesAsync(System.Data.Common.DbConnection connection, string? schema, CancellationToken cancellationToken) =>
            inner.ListTablesAsync(connection, schema, cancellationToken);

        public Task<TableDescription?> DescribeTableAsync(System.Data.Common.DbConnection connection, string table, CancellationToken cancellationToken) =>
            inner.DescribeTableAsync(connection, table, cancellationToken);

        public LocalMcpException? TranslateException(Exception exception) => inner.TranslateException(exception);
    }

    /// <summary>Each timestamp read advances the clock by a fixed step.</summary>
    private sealed class SteppingTimeProvider(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, step.Ticks) - step.Ticks;
    }
}
