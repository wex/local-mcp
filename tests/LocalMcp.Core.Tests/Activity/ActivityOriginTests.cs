using LocalMcp.Core.Activity;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Activity;

/// <summary>The origin column (decision 0001, 4.6): stored, filtered, and absent in old files.</summary>
public sealed class ActivityOriginTests : ActivityLogFixture
{
    private static readonly ActivityFilter All = new() { Limit = 10_000 };

    [Fact]
    public async Task Every_origin_round_trips_and_a_missing_one_stays_null()
    {
        var log = OpenLog();
        var pipe = Entry(T0) with { Origin = ClientOrigin.Pipe };
        var http = Entry(T0.AddSeconds(1)) with { Origin = ClientOrigin.Http };
        var remote = Entry(T0.AddSeconds(2)) with { Origin = ClientOrigin.Remote };
        var none = Entry(T0.AddSeconds(3));
        foreach (var entry in new[] { pipe, http, remote, none })
        {
            await log.AppendAsync(entry, Ct);
        }

        Assert.Equal([none, remote, http, pipe], await log.QueryAsync(All, Ct));

        using var raw = OpenRaw();
        using var command = raw.CreateCommand();
        command.CommandText = "SELECT group_concat(coalesce(origin, 'NULL'), ',') FROM (SELECT origin FROM activity ORDER BY seq);";
        Assert.Equal("pipe,http,remote,NULL", command.ExecuteScalar());
    }

    [Fact]
    public async Task The_origin_filter_matches_exactly_and_never_matches_entries_without_one()
    {
        var log = OpenLog();
        var pipe = Entry(T0) with { Origin = ClientOrigin.Pipe };
        var remote1 = Entry(T0.AddSeconds(1)) with { Origin = ClientOrigin.Remote };
        var none = Entry(T0.AddSeconds(2));
        var remote2 = Entry(T0.AddSeconds(3), tool: "list_profiles") with { Origin = ClientOrigin.Remote };
        foreach (var entry in new[] { pipe, remote1, none, remote2 })
        {
            await log.AppendAsync(entry, Ct);
        }

        Assert.Equal([remote2, remote1], await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Remote }, Ct));
        Assert.Equal([pipe], await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Pipe }, Ct));
        Assert.Empty(await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Http }, Ct));
        Assert.Equal([remote2], await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Remote, Tool = "list_profiles" }, Ct));
        Assert.Equal(4, (await log.QueryAsync(All, Ct)).Count);
    }

    [Fact]
    public async Task A_version_2_file_gets_the_column_and_its_old_rows_read_without_an_origin()
    {
        // The schema and an entry exactly as version 2 wrote them.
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
                ALTER TABLE activity ADD COLUMN arguments_json TEXT;
                INSERT INTO activity (id, ts, offset_min, client, session_id, tool, profile, profile_key, statement, parameters_json, row_count, elapsed_ms, error, message, arguments_json)
                VALUES ($id, $ts, 0, 'claude-code', 's1', 'db_tables', 'local', 'LOCAL', NULL, NULL, 3, 4, NULL, NULL, '{"schema":"main"}');
                PRAGMA user_version = 2;
                """;
            command.Parameters.AddWithValue("$id", oldId.ToString("D"));
            command.Parameters.AddWithValue("$ts", T0.UtcTicks);
            command.ExecuteNonQuery();
        }

        var log = OpenLog();
        var old = Assert.Single(await log.QueryAsync(All, Ct));
        Assert.Equal(oldId, old.Id);
        Assert.Null(old.Origin);
        Assert.Equal("""{"schema":"main"}""", old.ArgumentsJson);

        var added = Entry(T0.AddSeconds(1)) with { Origin = ClientOrigin.Remote };
        await log.AppendAsync(added, Ct);
        Assert.Equal([added, old], await log.QueryAsync(All, Ct));
        Assert.Equal([added], await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Remote }, Ct));
        Assert.Empty(await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Pipe }, Ct));
        log.Dispose();

        using var check = OpenRaw();
        using var query = check.CreateCommand();
        query.CommandText = "PRAGMA user_version;";
        Assert.Equal(ActivitySchema.CurrentVersion, Convert.ToInt32(query.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_activity_origin_ts';";
        Assert.Equal(1L, query.ExecuteScalar());
    }

    [Fact]
    public async Task An_origin_this_build_does_not_know_reads_as_null()
    {
        var log = OpenLog();
        var entry = Entry(T0) with { Origin = ClientOrigin.Remote };
        await log.AppendAsync(entry, Ct);

        using (var raw = OpenRaw())
        {
            using var command = raw.CreateCommand();
            command.CommandText = "UPDATE activity SET origin = 'satellite';";
            command.ExecuteNonQuery();
        }

        var read = Assert.Single(await log.QueryAsync(All, Ct));
        Assert.Null(read.Origin);
        Assert.Empty(await log.QueryAsync(new ActivityFilter { Origin = ClientOrigin.Remote }, Ct));
    }
}
