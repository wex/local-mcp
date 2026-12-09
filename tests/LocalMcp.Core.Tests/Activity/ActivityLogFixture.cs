using LocalMcp.Core.Activity;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Tests.Activity;

/// <summary>A temp data folder per test, with helpers to open logs on it and clean it up.</summary>
public abstract class ActivityLogFixture : IDisposable
{
    private readonly List<SqliteActivityLog> _logs = [];

    protected ActivityLogFixture()
    {
        Paths = AppPaths.ForTemp();
    }

    protected AppPaths Paths { get; }

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static DateTimeOffset T0 { get; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    protected string DbPath => Path.Combine(Paths.DataDirectory, SqliteActivityLog.FileName);

    public void Dispose()
    {
        foreach (var log in _logs)
        {
            log.Dispose();
        }

        var root = Path.GetDirectoryName(Paths.DataDirectory)!;
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort; the folder is under the temp directory.
        }

        GC.SuppressFinalize(this);
    }

    protected SqliteActivityLog OpenLog(TimeProvider? timeProvider = null, int busyTimeoutSeconds = 5)
    {
        var log = new SqliteActivityLog(Paths, timeProvider ?? TimeProvider.System, logger: null, busyTimeoutSeconds);
        _logs.Add(log);
        return log;
    }

    /// <summary>A connection outside the log's pool, closed for real on dispose.</summary>
    protected SqliteConnection OpenRaw()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        connection.Open();
        return connection;
    }

    protected static ActivityEntry Entry(
        DateTimeOffset timestamp,
        string client = "claude-code",
        string tool = "db_query",
        string? profile = "local",
        string? statement = "SELECT 1",
        ErrorCode? error = null) => new()
        {
            Timestamp = timestamp,
            Client = client,
            SessionId = "session-1",
            Tool = tool,
            Profile = profile,
            Statement = statement,
            ElapsedMs = 3,
            Error = error,
            Message = error is null ? null : "failed",
        };
}
