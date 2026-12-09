using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;
using LocalMcp.Core.Data.Sqlite;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Tests.Data;

/// <summary>
/// Stand-in for WP 1A's lexer: rewrites every <c>?</c> to the dialect's placeholder and drops
/// one trailing <c>;</c>. Knows nothing about literals, which is enough for these tests.
/// </summary>
internal sealed class FakeSqlPreparer : ISqlPreparer
{
    public PreparedSql Prepare(string sql, SqlDialect dialect)
    {
        var text = sql.Trim();
        if (text.EndsWith(';'))
        {
            text = text[..^1];
        }

        if (text.Length == 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, "Empty statement.");
        }

        var builder = new StringBuilder();
        var count = 0;
        foreach (var c in text)
        {
            if (c != '?')
            {
                builder.Append(c);
                continue;
            }

            count++;
            builder.Append(dialect == SqlDialect.PostgreSql ? "$" : "@p").Append(count.ToString(CultureInfo.InvariantCulture));
        }

        return new PreparedSql(builder.ToString(), count);
    }
}

/// <summary>JSON options that leave <c>+</c> and non-ASCII text unescaped, so expected values read naturally.</summary>
internal static class DataTestJson
{
    public static JsonSerializerOptions Relaxed { get; } = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>A SQLite file in the temp folder, created with <paramref name="setupSql"/> and deleted on dispose.</summary>
internal sealed class TempSqliteDatabase : IDisposable
{
    public TempSqliteDatabase(string setupSql = "")
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "local-mcp-tests");
        Directory.CreateDirectory(directory);
        Path = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".db");
        Execute(setupSql.Length == 0 ? "PRAGMA user_version = 1" : setupSql);
    }

    public string Path { get; }

    public void Execute(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public object? Scalar(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        foreach (var file in new[] { Path, Path + "-journal", Path + "-wal", Path + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A leftover temp file is harmless.
            }
        }
    }
}

/// <summary>A <see cref="QueryRunner"/> over one SQLite profile, wired with in-memory fakes.</summary>
internal sealed class RunnerFixture : IDisposable
{
    public RunnerFixture(TempSqliteDatabase database, WriteMode writeMode = WriteMode.Never, QueryLimits? ceiling = null, bool enabled = true)
    {
        Profile = TestProfiles.Sqlite("local", database.Path, writeMode) with
        {
            QueryCeiling = ceiling ?? QueryLimits.Default,
            EnabledForAgents = enabled,
        };
        Profiles = new InMemoryProfileStore(Profile);
        Runner = new QueryRunner(Profiles, new InMemorySecretStore(), [new SqliteDriver()], new FakeSqlPreparer(), Pause, TimeProvider.System);
    }

    public Profile Profile { get; }

    public InMemoryProfileStore Profiles { get; }

    public PauseState Pause { get; } = new();

    public QueryRunner Runner { get; }

    public Task<QueryResult> QueryAsync(string sql, params object?[] parameters) =>
        Runner.QueryAsync(new StatementRequest(Profile.Name, sql, parameters), TestContext.Current.CancellationToken);

    public Task<QueryResult> QueryAsync(string sql, RequestedLimits limits) =>
        Runner.QueryAsync(new StatementRequest(Profile.Name, sql, [], limits), TestContext.Current.CancellationToken);

    public Task<ExecResult> ExecAsync(string sql, params object?[] parameters) =>
        Runner.ExecAsync(new StatementRequest(Profile.Name, sql, parameters), TestContext.Current.CancellationToken);

    public void Dispose() => Pause.Dispose();
}
