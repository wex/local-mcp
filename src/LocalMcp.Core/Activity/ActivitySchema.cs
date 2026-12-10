using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Activity;

/// <summary>
/// Schema of <c>activity.db</c> and its migrations. The schema version is kept in
/// <c>PRAGMA user_version</c>: 0 is an empty file, and migration <c>n</c> (1-based) takes
/// the file from version <c>n - 1</c> to <c>n</c>. Add new migrations to the end of
/// <see cref="Migrations"/>; never edit one that has shipped.
/// </summary>
internal static class ActivitySchema
{
    /// <summary>
    /// Columns: <c>ts</c> is the timestamp as UTC ticks and <c>offset_min</c> its original
    /// offset, so filters compare instants and the entry round-trips unchanged.
    /// <c>profile_key</c> is the profile name upper-cased (invariant) for the case-insensitive
    /// profile filter. <c>error</c> is the wire form of <see cref="ErrorCode"/>; <c>origin</c>
    /// is <see cref="ClientOrigin"/> in lower case (<see cref="OriginToText"/>). There is no
    /// column for result data on purpose (SPEC 7.3).
    /// </summary>
    private static readonly string[] Migrations =
    [
        """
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
        """,

        // Version 2: the call's non-SQL arguments (table, schema, path, script name, ...) as a
        // JSON object. Older rows keep NULL; their arguments, if any, are in the statement.
        """
        ALTER TABLE activity ADD COLUMN arguments_json TEXT;
        """,

        // Version 3 (decision 0001): how the session reached the app, as 'pipe', 'http' or
        // 'remote'. Older rows keep NULL and read back without an origin.
        """
        ALTER TABLE activity ADD COLUMN origin TEXT;
        CREATE INDEX ix_activity_origin_ts ON activity (origin, ts);
        """,

        // Version 4 (PLAN 7g): the HTTP status of an API call. Older rows keep NULL.
        """
        ALTER TABLE activity ADD COLUMN http_status INTEGER;
        """,
    ];

    public static int CurrentVersion => Migrations.Length;

    /// <summary>The stored form of an origin: <c>pipe</c>, <c>http</c> or <c>remote</c>.</summary>
    public static string OriginToText(ClientOrigin origin) => origin switch
    {
        ClientOrigin.Pipe => "pipe",
        ClientOrigin.Http => "http",
        ClientOrigin.Remote => "remote",
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
    };

    /// <summary>The origin stored as <paramref name="text"/>; null for a value this build does not know.</summary>
    public static ClientOrigin? OriginFromText(string text) => text switch
    {
        "pipe" => ClientOrigin.Pipe,
        "http" => ClientOrigin.Http,
        "remote" => ClientOrigin.Remote,
        _ => null,
    };

    /// <summary>Switches the file to WAL and brings the schema to <see cref="CurrentVersion"/>.</summary>
    /// <exception cref="LocalMcpException">The file was written by a newer version of local-mcp.</exception>
    public static void Migrate(SqliteConnection connection)
    {
        Execute(connection, "PRAGMA journal_mode = WAL;");

        using var transaction = connection.BeginTransaction(deferred: false);
        var version = Convert.ToInt32(Scalar(connection, transaction, "PRAGMA user_version;"), System.Globalization.CultureInfo.InvariantCulture);
        if (version > CurrentVersion)
        {
            throw CoreText.Error(ErrorCode.Internal, "Activity.NewerSchema", version, CurrentVersion);
        }

        for (var next = version + 1; next <= CurrentVersion; next++)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = Migrations[next - 1];
            command.ExecuteNonQuery();
        }

        if (version != CurrentVersion)
        {
            // PRAGMA does not take parameters; the value is an int from this class.
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "PRAGMA user_version = " + CurrentVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
