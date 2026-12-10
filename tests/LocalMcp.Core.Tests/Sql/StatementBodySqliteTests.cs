using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Sql;
using LocalMcp.Core.Tests.Data;
using LocalMcp.Testing;

namespace LocalMcp.Core.Tests.Sql;

/// <summary>A SQLite trigger with a multi-statement body through the real pipeline: lexer, query runner, driver.</summary>
public sealed class StatementBodySqliteTests : IDisposable
{
    private readonly TempSqliteDatabase _database = new(
        "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT); CREATE TABLE log (id INTEGER, note TEXT); CREATE TABLE keep (x INTEGER);");

    private readonly PauseState _pause = new();
    private readonly Profile _profile;
    private readonly QueryRunner _runner;

    public StatementBodySqliteTests()
    {
        _profile = TestProfiles.Sqlite("lite", _database.Path, WriteMode.Allow);
        _runner = new QueryRunner(new InMemoryProfileStore(_profile), new InMemorySecretStore(), [new SqliteDriver()], new SqlPreparer(), _pause, TimeProvider.System);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_trigger_with_several_statements_is_created_and_fires()
    {
        await ExecAsync(
            """
            CREATE TRIGGER t_ins AFTER INSERT ON t
            WHEN new.a IS NOT NULL
            BEGIN
              INSERT INTO log VALUES (new.id, 'first; ' || CASE WHEN new.a = 'x' THEN 'x' ELSE 'other' END);
              INSERT INTO log VALUES (new.id, 'second END;');
            END;
            """);

        await ExecAsync("INSERT INTO t VALUES (?, ?)", 1L, "x");

        Assert.Equal(["first; x", "second END;"], Notes());
    }

    [Fact]
    public async Task A_second_statement_after_the_body_is_rejected_before_anything_runs()
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => ExecAsync(
            "CREATE TRIGGER t_ins AFTER INSERT ON t BEGIN INSERT INTO log VALUES (new.id, 'x'); END; DROP TABLE keep"));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger'"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'keep'"));
    }

    [Fact]
    public async Task Creating_a_trigger_in_a_read_only_call_is_a_read_only_violation()
    {
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => _runner.QueryAsync(
            new StatementRequest(_profile.Name, "CREATE TRIGGER t_ins AFTER INSERT ON t BEGIN DELETE FROM keep; INSERT INTO log VALUES (1, 'x'); END", []),
            Ct));

        Assert.Equal(ErrorCode.ReadOnlyViolation, ex.Code);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger'"));
    }

    public void Dispose()
    {
        _pause.Dispose();
        _database.Dispose();
    }

    private Task<ExecResult> ExecAsync(string sql, params object?[] parameters) =>
        _runner.ExecAsync(new StatementRequest(_profile.Name, sql, parameters), Ct);

    private long Scalar(string sql) => Convert.ToInt64(_database.Scalar(sql), CultureInfo.InvariantCulture);

    private List<string> Notes()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT note FROM log ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var notes = new List<string>();
        while (reader.Read())
        {
            notes.Add(reader.GetString(0));
        }

        return notes;
    }
}
