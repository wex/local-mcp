using LocalMcp.Core.Activity;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Activity;

public sealed class SqliteActivityLogTests : ActivityLogFixture
{
    private static readonly ActivityFilter All = new() { Limit = 10_000 };

    [Fact]
    public async Task Every_field_round_trips()
    {
        var log = OpenLog();
        var full = new ActivityEntry
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTimeOffset(2026, 12, 10, 9, 30, 15, 123, TimeSpan.FromHours(2)).AddTicks(4567),
            Client = "Claude Code",
            SessionId = "4f0c2c1e",
            Tool = "db_exec",
            Profile = "Myynti",
            Statement = "UPDATE t SET nimi = ? WHERE id = ?",
            ParametersJson = """["Äänekoski", 42]""",
            ArgumentsJson = """{"table":"tilaukset","replace":true}""",
            RowCount = 1_234_567_890_123,
            HttpStatus = 409,
            ElapsedMs = 9_876_543_210,
            Error = ErrorCode.ApprovalDenied,
            Message = "The user refused.",
        };
        var minimal = new ActivityEntry
        {
            Timestamp = full.Timestamp.AddMinutes(-1),
            Client = "c",
            SessionId = "s",
            Tool = "list_profiles",
        };

        await log.AppendAsync(full, Ct);
        await log.AppendAsync(minimal, Ct);
        var read = await log.QueryAsync(All, Ct);

        Assert.Equal([full, minimal], read);
        Assert.Equal(TimeSpan.FromHours(2), read[0].Timestamp.Offset);
    }

    [Fact]
    public async Task Every_error_code_round_trips()
    {
        var log = OpenLog();
        var codes = Enum.GetValues<ErrorCode>();
        for (var i = 0; i < codes.Length; i++)
        {
            await log.AppendAsync(Entry(T0.AddSeconds(i), error: codes[i]), Ct);
        }

        var read = await log.QueryAsync(All, Ct);

        Assert.Equal(codes.Reverse(), read.Select(e => e.Error!.Value));
    }

    [Fact]
    public async Task From_and_to_are_inclusive_and_compare_instants()
    {
        var log = OpenLog();
        for (var i = 0; i < 5; i++)
        {
            await log.AppendAsync(Entry(T0.AddMinutes(i), statement: $"q{i}"), Ct);
        }

        // T0 + 1 min expressed in another offset is the same instant.
        var from = T0.AddMinutes(1).ToOffset(TimeSpan.FromHours(-5));
        var read = await log.QueryAsync(new ActivityFilter { From = from, To = T0.AddMinutes(3) }, Ct);

        Assert.Equal(["q3", "q2", "q1"], read.Select(e => e.Statement));
    }

    [Fact]
    public async Task Client_and_tool_filters_match_exactly()
    {
        var log = OpenLog();
        await log.AppendAsync(Entry(T0, client: "a", tool: "db_query", statement: "1"), Ct);
        await log.AppendAsync(Entry(T0, client: "b", tool: "db_query", statement: "2"), Ct);
        await log.AppendAsync(Entry(T0, client: "a", tool: "db_exec", statement: "3"), Ct);
        await log.AppendAsync(Entry(T0, client: "A", tool: "db_query", statement: "4"), Ct);

        Assert.Equal(["3", "1"], (await log.QueryAsync(new ActivityFilter { Client = "a" }, Ct)).Select(e => e.Statement));
        Assert.Equal(["3"], (await log.QueryAsync(new ActivityFilter { Tool = "db_exec" }, Ct)).Select(e => e.Statement));
        Assert.Equal(["1"], (await log.QueryAsync(new ActivityFilter { Client = "a", Tool = "db_query" }, Ct)).Select(e => e.Statement));
    }

    [Fact]
    public async Task Profile_filter_ignores_case_and_skips_entries_without_profile()
    {
        var log = OpenLog();
        await log.AppendAsync(Entry(T0, profile: "Myynti", statement: "1"), Ct);
        await log.AppendAsync(Entry(T0, profile: "other", statement: "2"), Ct);
        await log.AppendAsync(Entry(T0, profile: null, statement: "3"), Ct);
        await log.AppendAsync(Entry(T0, profile: "ÄLÄ", statement: "4"), Ct);

        Assert.Equal(["1"], (await log.QueryAsync(new ActivityFilter { Profile = "MYYNTI" }, Ct)).Select(e => e.Statement));
        Assert.Equal(["4"], (await log.QueryAsync(new ActivityFilter { Profile = "älä" }, Ct)).Select(e => e.Statement));
    }

    [Fact]
    public async Task Failures_only_returns_entries_with_an_error()
    {
        var log = OpenLog();
        await log.AppendAsync(Entry(T0, statement: "ok"), Ct);
        await log.AppendAsync(Entry(T0, statement: "bad", error: ErrorCode.QueryError), Ct);
        await log.AppendAsync(Entry(T0, statement: "slow", error: ErrorCode.Timeout), Ct);

        var read = await log.QueryAsync(new ActivityFilter { FailuresOnly = true }, Ct);

        Assert.Equal(["slow", "bad"], read.Select(e => e.Statement));
    }

    [Theory]
    [InlineData("from ORDERS", new[] { "select * from orders" })]
    [InlineData("SÄÄNNÖT", new[] { "select * from säännöt" })]
    [InlineData("100%", new[] { "select '100%'" })]
    [InlineData("a_b", new[] { "select a_b from t" })]
    [InlineData("c\\d", new[] { "select 'c\\d'" })]
    [InlineData("nothing", new string[0])]
    public async Task Text_filter_matches_statement_case_insensitively_and_literally(string text, string[] expected)
    {
        var log = OpenLog();
        string?[] statements =
        [
            "select * from orders",
            "select * from säännöt",
            "select '100%'",
            "select 1000",
            "select a_b from t",
            "select axb from t",
            "select 'c\\d'",
            "select 'cxd'",
            null,
        ];
        for (var i = 0; i < statements.Length; i++)
        {
            await log.AppendAsync(Entry(T0.AddSeconds(-i), statement: statements[i]), Ct);
        }

        var read = await log.QueryAsync(new ActivityFilter { Text = text }, Ct);

        Assert.Equal(expected, read.Select(e => e.Statement));
    }

    [Fact]
    public async Task Text_filter_also_matches_the_arguments()
    {
        var log = OpenLog();
        await log.AppendAsync(Entry(T0, tool: "db_describe", statement: null) with { ArgumentsJson = """{"table":"Tilaukset"}""" }, Ct);
        await log.AppendAsync(Entry(T0.AddSeconds(-1), tool: "workspace_load", statement: "select * from orders") with { ArgumentsJson = """{"table":"orders_copy"}""" }, Ct);
        await log.AppendAsync(Entry(T0.AddSeconds(-2), tool: "db_query", statement: "select * from tilaukset"), Ct);
        await log.AppendAsync(Entry(T0.AddSeconds(-3), tool: "list_profiles", statement: null), Ct);

        Assert.Equal(["db_describe", "db_query"], (await log.QueryAsync(new ActivityFilter { Text = "TILAUKSET" }, Ct)).Select(e => e.Tool));
        Assert.Equal(["workspace_load"], (await log.QueryAsync(new ActivityFilter { Text = "orders_copy" }, Ct)).Select(e => e.Tool));
        Assert.Equal(["workspace_load"], (await log.QueryAsync(new ActivityFilter { Text = "orders" }, Ct)).Select(e => e.Tool));
        Assert.Empty(await log.QueryAsync(new ActivityFilter { Text = "rs%copy" }, Ct)); // '%' is literal in the arguments too
    }

    [Fact]
    public async Task Filters_combine()
    {
        var log = OpenLog();
        await log.AppendAsync(Entry(T0, client: "a", profile: "p", statement: "select x", error: ErrorCode.QueryError), Ct);
        await log.AppendAsync(Entry(T0, client: "a", profile: "p", statement: "select x"), Ct);
        await log.AppendAsync(Entry(T0, client: "b", profile: "p", statement: "select x", error: ErrorCode.QueryError), Ct);
        await log.AppendAsync(Entry(T0.AddDays(-2), client: "a", profile: "p", statement: "select x", error: ErrorCode.QueryError), Ct);

        var read = await log.QueryAsync(
            new ActivityFilter
            {
                From = T0.AddDays(-1),
                To = T0,
                Client = "a",
                Tool = "db_query",
                Profile = "P",
                FailuresOnly = true,
                Text = "X",
            },
            Ct);

        var only = Assert.Single(read);
        Assert.Equal(T0, only.Timestamp);
        Assert.Equal(ErrorCode.QueryError, only.Error);
    }

    [Fact]
    public async Task Results_are_newest_first_and_ties_keep_the_latest_append_first()
    {
        var log = OpenLog();
        await log.AppendAsync(Entry(T0.AddMinutes(2), statement: "late"), Ct);
        await log.AppendAsync(Entry(T0, statement: "early"), Ct);
        await log.AppendAsync(Entry(T0.AddMinutes(1), statement: "tie-1"), Ct);
        await log.AppendAsync(Entry(T0.AddMinutes(1), statement: "tie-2"), Ct);

        var read = await log.QueryAsync(new ActivityFilter(), Ct);

        Assert.Equal(["late", "tie-2", "tie-1", "early"], read.Select(e => e.Statement));
    }

    [Fact]
    public async Task Limit_caps_the_newest_entries()
    {
        var log = OpenLog();
        for (var i = 0; i < 10; i++)
        {
            await log.AppendAsync(Entry(T0.AddSeconds(i), statement: $"q{i}"), Ct);
        }

        Assert.Equal(["q9", "q8", "q7"], (await log.QueryAsync(new ActivityFilter { Limit = 3 }, Ct)).Select(e => e.Statement));
        Assert.Empty(await log.QueryAsync(new ActivityFilter { Limit = 0 }, Ct));
        Assert.Equal(10, (await log.QueryAsync(new ActivityFilter(), Ct)).Count);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => log.QueryAsync(new ActivityFilter { Limit = -1 }, Ct));
    }

    [Fact]
    public async Task Default_limit_is_500()
    {
        var log = OpenLog();
        for (var i = 0; i < 510; i++)
        {
            await log.AppendAsync(Entry(T0.AddSeconds(i)), Ct);
        }

        Assert.Equal(500, (await log.QueryAsync(new ActivityFilter(), Ct)).Count);
    }

    [Fact]
    public async Task Concurrent_appends_lose_nothing()
    {
        const int Tasks = 20;
        const int PerTask = 50;
        var log = OpenLog();
        var raised = 0;
        log.Appended += (_, _) => Interlocked.Increment(ref raised);

        await Task.WhenAll(Enumerable.Range(0, Tasks).Select(t => Task.Run(
            async () =>
            {
                for (var i = 0; i < PerTask; i++)
                {
                    await log.AppendAsync(Entry(T0.AddMilliseconds(i), client: $"client-{t}", statement: $"{t}:{i}"), Ct);
                }
            },
            Ct)));

        var read = await log.QueryAsync(All, Ct);
        Assert.Equal(Tasks * PerTask, read.Count);
        Assert.Equal(Tasks * PerTask, read.Select(e => e.Id).Distinct().Count());
        Assert.Equal(Tasks * PerTask, read.Select(e => e.Statement).Distinct().Count());
        Assert.Equal(Tasks * PerTask, raised);
        for (var t = 0; t < Tasks; t++)
        {
            Assert.Equal(PerTask, (await log.QueryAsync(new ActivityFilter { Client = $"client-{t}" }, Ct)).Count);
        }
    }

    [Fact]
    public async Task Appended_is_raised_after_the_entry_is_stored()
    {
        var log = OpenLog();
        var entry = Entry(T0);
        ActivityEntry? seen = null;
        var storedWhenRaised = false;
        log.Appended += (sender, e) =>
        {
            Assert.Same(log, sender);
            seen = e;
            storedWhenRaised = log.QueryAsync(new ActivityFilter(), CancellationToken.None).GetAwaiter().GetResult().Any(x => x.Id == e.Id);
        };

        await log.AppendAsync(entry, Ct);

        Assert.Same(entry, seen);
        Assert.True(storedWhenRaised);
    }

    [Fact]
    public async Task A_failing_subscriber_does_not_fail_the_append_or_other_subscribers()
    {
        var log = OpenLog();
        var second = false;
        log.Appended += (_, _) => throw new InvalidOperationException("UI bug");
        log.Appended += (_, _) => second = true;

        await log.AppendAsync(Entry(T0), Ct);

        Assert.True(second);
        Assert.Single(await log.QueryAsync(All, Ct));
    }

    [Fact]
    public async Task Prune_deletes_strictly_older_entries_and_returns_the_count()
    {
        var log = OpenLog();
        for (var i = 0; i < 5; i++)
        {
            await log.AppendAsync(Entry(T0.AddDays(-i), statement: $"d{i}"), Ct);
        }

        Assert.Equal(2, await log.PruneAsync(T0.AddDays(-2), Ct));
        Assert.Equal(["d0", "d1", "d2"], (await log.QueryAsync(All, Ct)).Select(e => e.Statement));
        Assert.Equal(0, await log.PruneAsync(T0.AddDays(-2), Ct));
    }

    [Fact]
    public async Task Reopening_the_file_keeps_entries_schema_and_wal_mode()
    {
        var first = OpenLog();
        var entry = Entry(T0);
        await first.AppendAsync(entry, Ct);
        first.Dispose();

        var second = OpenLog();
        Assert.Equal([entry], await second.QueryAsync(All, Ct));
        await second.AppendAsync(Entry(T0.AddSeconds(1)), Ct);
        Assert.Equal(2, (await second.QueryAsync(All, Ct)).Count);
        second.Dispose();

        using var raw = OpenRaw();
        using var command = raw.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(ActivitySchema.CurrentVersion, Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", command.ExecuteScalar());
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name LIKE 'ix_activity_%';";
        Assert.Equal(6L, command.ExecuteScalar());
    }

    [Fact]
    public async Task A_version_1_file_is_migrated_in_place_and_keeps_its_entries()
    {
        // The schema and an entry exactly as version 1 (WP 1F) wrote them.
        Directory.CreateDirectory(Paths.DataDirectory);
        var oldId = Guid.NewGuid();
        using (var raw = OpenRaw())
        {
            using var command = raw.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE activity (
                    seq             INTEGER PRIMARY KEY,
                    id              TEXT    NOT NULL UNIQUE,
                    ts              INTEGER NOT NULL,
                    offset_min      INTEGER NOT NULL,
                    client          TEXT    NOT NULL,
                    session_id      TEXT    NOT NULL,
                    tool            TEXT    NOT NULL,
                    profile         TEXT,
                    profile_key     TEXT,
                    statement       TEXT,
                    parameters_json TEXT,
                    row_count       INTEGER,
                    elapsed_ms      INTEGER NOT NULL,
                    error           TEXT,
                    message         TEXT
                );
                CREATE INDEX ix_activity_ts ON activity (ts);
                CREATE INDEX ix_activity_client_ts ON activity (client, ts);
                CREATE INDEX ix_activity_tool_ts ON activity (tool, ts);
                CREATE INDEX ix_activity_profile_ts ON activity (profile_key, ts);
                CREATE INDEX ix_activity_failures_ts ON activity (ts) WHERE error IS NOT NULL;
                INSERT INTO activity (id, ts, offset_min, client, session_id, tool, profile, profile_key, statement, parameters_json, row_count, elapsed_ms, error, message)
                VALUES ($id, $ts, 120, 'claude-code', 's1', 'db_describe', 'Myynti', 'MYYNTI', 'orders', NULL, NULL, 7, NULL, NULL);
                PRAGMA user_version = 1;
                """;
            command.Parameters.AddWithValue("$id", oldId.ToString("D"));
            command.Parameters.AddWithValue("$ts", T0.UtcTicks);
            command.ExecuteNonQuery();
        }

        var log = OpenLog();
        var old = Assert.Single(await log.QueryAsync(All, Ct));
        Assert.Equal(oldId, old.Id);
        Assert.Equal("orders", old.Statement);
        Assert.Null(old.ArgumentsJson);
        Assert.Null(old.Origin);
        Assert.Equal(T0.ToOffset(TimeSpan.FromHours(2)), old.Timestamp);

        var added = Entry(T0.AddSeconds(1), tool: "db_describe", statement: null) with { ArgumentsJson = """{"table":"orders"}""" };
        await log.AppendAsync(added, Ct);
        Assert.Equal([added, old], await log.QueryAsync(All, Ct));
        Assert.Equal([added, old], await log.QueryAsync(new ActivityFilter { Text = "ORDERS" }, Ct));
        log.Dispose();

        using var check = OpenRaw();
        using var query = check.CreateCommand();
        query.CommandText = "PRAGMA user_version;";
        Assert.Equal(ActivitySchema.CurrentVersion, Convert.ToInt32(query.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(4, ActivitySchema.CurrentVersion);
        query.CommandText = "SELECT count(*) FROM pragma_table_info('activity') WHERE name = 'arguments_json';";
        Assert.Equal(1L, query.ExecuteScalar());
        query.CommandText = "SELECT count(*) FROM pragma_table_info('activity') WHERE name = 'http_status';";
        Assert.Equal(1L, query.ExecuteScalar());
        Assert.Null(old.HttpStatus);
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name LIKE 'ix_activity_%';";
        Assert.Equal(6L, query.ExecuteScalar());
    }

    [Fact]
    public async Task A_schema_newer_than_this_build_is_refused_without_touching_the_file()
    {
        Directory.CreateDirectory(Paths.DataDirectory);
        using (var raw = OpenRaw())
        {
            using var command = raw.CreateCommand();
            command.CommandText = "CREATE TABLE keep (x); PRAGMA user_version = 99;";
            command.ExecuteNonQuery();
        }

        var log = OpenLog();
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => log.AppendAsync(Entry(T0), Ct));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("99", ex.Message, StringComparison.Ordinal);
        Assert.Null(log.QuarantinedFilePath);
        log.Dispose();

        using var check = OpenRaw();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'keep';";
        Assert.Equal(1L, query.ExecuteScalar());
    }

    [Fact]
    public async Task A_corrupt_file_is_moved_aside_and_a_new_log_is_started()
    {
        Directory.CreateDirectory(Paths.DataDirectory);
        var garbage = Enumerable.Range(0, 8192).Select(i => (byte)(i * 31)).ToArray();
        await File.WriteAllBytesAsync(DbPath, garbage, Ct);

        var log = OpenLog();
        await log.AppendAsync(Entry(T0), Ct);

        Assert.Single(await log.QueryAsync(All, Ct));
        Assert.NotNull(log.QuarantinedFilePath);
        Assert.StartsWith(DbPath + ".corrupt-", log.QuarantinedFilePath, StringComparison.Ordinal);
        Assert.Equal(garbage, await File.ReadAllBytesAsync(log.QuarantinedFilePath, Ct));
    }

    [Fact]
    public async Task Append_throws_when_the_file_stays_locked_and_stores_nothing()
    {
        var log = OpenLog(busyTimeoutSeconds: 1);
        await log.AppendAsync(Entry(T0, statement: "before"), Ct);
        var raised = 0;
        log.Appended += (_, _) => raised++;

        using (var holder = OpenRaw())
        {
            using var command = holder.CreateCommand();
            command.CommandText = "BEGIN EXCLUSIVE;";
            command.ExecuteNonQuery();

            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => log.AppendAsync(Entry(T0, statement: "locked"), Ct));
            Assert.Equal(ErrorCode.Internal, ex.Code);
            Assert.Contains("locked", ex.Message, StringComparison.Ordinal);

            command.CommandText = "ROLLBACK;";
            command.ExecuteNonQuery();
        }

        Assert.Equal(0, raised);
        await log.AppendAsync(Entry(T0, statement: "after"), Ct);
        Assert.Equal(["after", "before"], (await log.QueryAsync(All, Ct)).Select(e => e.Statement));
    }

    [Fact]
    public async Task Disposed_log_refuses_calls()
    {
        var log = OpenLog();
        log.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => log.AppendAsync(Entry(T0), Ct));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("50%", "50\\%")]
    [InlineData("a_b", "a\\_b")]
    [InlineData("c\\d", "c\\\\d")]
    [InlineData("\\%_", "\\\\\\%\\_")]
    public void Like_wildcards_are_escaped(string input, string expected) =>
        Assert.Equal(expected, SqliteActivityLog.EscapeLike(input));

    [Fact]
    public void Module_registers_the_sqlite_log_and_retention()
    {
        var services = new ServiceCollection()
            .AddSingleton(Paths)
            .AddServiceModules(typeof(ServiceModules).Assembly);
        using var provider = services.BuildServiceProvider();

        var log = provider.GetRequiredService<IActivityLog>();
        var sqlite = Assert.IsType<SqliteActivityLog>(log);
        Assert.Same(sqlite, provider.GetRequiredService<SqliteActivityLog>());
        Assert.Equal(DbPath, sqlite.FilePath);
        Assert.Equal(ActivityRetention.DefaultPeriod, provider.GetRequiredService<ActivityRetention>().Period);
    }
}
