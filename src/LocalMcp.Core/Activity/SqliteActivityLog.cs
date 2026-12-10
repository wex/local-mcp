using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Core.Activity;

/// <summary>
/// <see cref="IActivityLog"/> on <c>activity.db</c> in <see cref="AppPaths.DataDirectory"/>
/// (SPEC 7.3). The file is in WAL mode, so the app can read while sessions append.
/// </summary>
/// <remarks>
/// <para>
/// <b>Concurrency.</b> Appends and prunes from this process are serialised by an in-process
/// gate, so concurrent sessions never compete for SQLite's write lock among themselves.
/// Queries do not take the gate; WAL lets them run alongside a write.
/// </para>
/// <para>
/// <b>Write failures.</b> If another process holds the write lock, SQLite is retried for up to
/// the busy timeout (5 seconds by default). If the entry still cannot be stored (lock not
/// released, file corrupt, disk full, I/O error), <see cref="AppendAsync"/> throws a
/// <see cref="LocalMcpException"/> with <see cref="ErrorCode.Internal"/>: the entry is not
/// stored and <see cref="Appended"/> is not raised. It never drops an entry silently. The
/// caller must not let this replace its own outcome: it should still return its result to
/// the agent and write the failure to the app log.
/// </para>
/// <para>
/// <b>Corrupt file at start-up.</b> If the file is not a readable SQLite database when it is
/// first opened, it is moved aside to <c>activity.db.corrupt-&lt;UTC time&gt;</c> (kept for
/// inspection, never deleted), a warning is logged and a new log is started. A newer schema
/// version than this build knows is not treated as corruption: the log then throws instead of
/// touching the file.
/// </para>
/// <para>
/// Only the fields of <see cref="ActivityEntry"/> are stored: statement text, parameters and
/// arguments, never result data. <see cref="ActivityFilter.Text"/> matches the statement and the
/// arguments JSON. <see cref="ActivityEntry.Origin"/> is stored since schema version 3; entries
/// written before it read back with a null origin and never match an origin filter.
/// </para>
/// </remarks>
public sealed partial class SqliteActivityLog : IActivityLog, IDisposable
{
    public const string FileName = "activity.db";

    private const string FoldFunction = "localmcp_fold";

    private static readonly Dictionary<string, ErrorCode> ErrorsByWire =
        Enum.GetValues<ErrorCode>().ToDictionary(c => c.ToWire(), StringComparer.Ordinal);

    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _initialized;
    private bool _disposed;

    public SqliteActivityLog(AppPaths paths, TimeProvider timeProvider, ILogger<SqliteActivityLog>? logger = null)
        : this(paths, timeProvider, logger, busyTimeoutSeconds: 5)
    {
    }

    internal SqliteActivityLog(AppPaths paths, TimeProvider timeProvider, ILogger? logger, int busyTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThan(busyTimeoutSeconds, 1);

        FilePath = Path.Combine(paths.DataDirectory, FileName);
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger.Instance;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = busyTimeoutSeconds,
        }.ToString();
    }

    public event EventHandler<ActivityEntry>? Appended;

    /// <summary>Full path of the database file.</summary>
    public string FilePath { get; }

    /// <summary>Where the corrupt file was moved at start-up, or null if that did not happen.</summary>
    public string? QuarantinedFilePath { get; private set; }

    public async Task AppendAsync(ActivityEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO activity (id, ts, offset_min, client, session_id, origin, tool, profile, profile_key,
                                      statement, parameters_json, arguments_json, row_count, elapsed_ms, error, message, http_status)
                VALUES ($id, $ts, $offset, $client, $session, $origin, $tool, $profile, $profileKey,
                        $statement, $parameters, $arguments, $rows, $elapsed, $error, $message, $httpStatus);
                """;
            command.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
            command.Parameters.AddWithValue("$ts", entry.Timestamp.UtcTicks);
            command.Parameters.AddWithValue("$offset", (int)entry.Timestamp.Offset.TotalMinutes);
            command.Parameters.AddWithValue("$client", entry.Client);
            command.Parameters.AddWithValue("$session", entry.SessionId);
            command.Parameters.AddWithValue("$origin", entry.Origin is { } origin ? ActivitySchema.OriginToText(origin) : (object)DBNull.Value);
            command.Parameters.AddWithValue("$tool", entry.Tool);
            command.Parameters.AddWithValue("$profile", (object?)entry.Profile ?? DBNull.Value);
            command.Parameters.AddWithValue("$profileKey", (object?)Fold(entry.Profile) ?? DBNull.Value);
            command.Parameters.AddWithValue("$statement", (object?)entry.Statement ?? DBNull.Value);
            command.Parameters.AddWithValue("$parameters", (object?)entry.ParametersJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$arguments", (object?)entry.ArgumentsJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$rows", (object?)entry.RowCount ?? DBNull.Value);
            command.Parameters.AddWithValue("$elapsed", entry.ElapsedMs);
            command.Parameters.AddWithValue("$error", (object?)entry.Error?.ToWire() ?? DBNull.Value);
            command.Parameters.AddWithValue("$message", (object?)entry.Message ?? DBNull.Value);
            command.Parameters.AddWithValue("$httpStatus", (object?)entry.HttpStatus ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw Failure("Activity.NotWritten", ex);
        }
        finally
        {
            _writeGate.Release();
        }

        RaiseAppended(entry);
    }

    public async Task<IReadOnlyList<ActivityEntry>> QueryAsync(ActivityFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegative(filter.Limit);
        if (filter.Limit == 0)
        {
            return [];
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            var where = new List<string>();

            if (filter.From is { } from)
            {
                where.Add("ts >= $from");
                command.Parameters.AddWithValue("$from", from.UtcTicks);
            }

            if (filter.To is { } to)
            {
                where.Add("ts <= $to");
                command.Parameters.AddWithValue("$to", to.UtcTicks);
            }

            if (filter.Client is { } client)
            {
                where.Add("client = $client");
                command.Parameters.AddWithValue("$client", client);
            }

            if (filter.Tool is { } tool)
            {
                where.Add("tool = $tool");
                command.Parameters.AddWithValue("$tool", tool);
            }

            if (filter.Origin is { } origin)
            {
                // Rows written before the origin was recorded hold NULL and never match.
                where.Add("origin = $origin");
                command.Parameters.AddWithValue("$origin", ActivitySchema.OriginToText(origin));
            }

            if (filter.Profile is { } profile)
            {
                where.Add("profile_key = $profileKey");
                command.Parameters.AddWithValue("$profileKey", Fold(profile));
            }

            if (filter.FailuresOnly)
            {
                where.Add("error IS NOT NULL");
            }

            if (!string.IsNullOrEmpty(filter.Text))
            {
                // SQLite's LIKE folds ASCII only, so both sides are folded in .NET first
                // (Unicode-aware, e.g. 'ä' matches 'Ä'); LIKE then does the substring match.
                // The text matches the statement or the other arguments (a table or path name).
                connection.CreateFunction<string, string>(FoldFunction, s => Fold(s)!, isDeterministic: true);
                where.Add("(" + FoldFunction + "(coalesce(statement, '')) LIKE $text ESCAPE '\\' OR "
                    + FoldFunction + "(coalesce(arguments_json, '')) LIKE $text ESCAPE '\\')");
                command.Parameters.AddWithValue("$text", "%" + EscapeLike(Fold(filter.Text)!) + "%");
            }

            var sql = new StringBuilder("""
                SELECT id, ts, offset_min, client, session_id, tool, profile, statement,
                       parameters_json, row_count, elapsed_ms, error, message, arguments_json, origin, http_status
                FROM activity
                """);
            if (where.Count > 0)
            {
                sql.Append(" WHERE ").AppendJoin(" AND ", where);
            }

            sql.Append(" ORDER BY ts DESC, seq DESC LIMIT $limit;");
            command.Parameters.AddWithValue("$limit", filter.Limit);

            // Only the constant fragments above are concatenated; every value is a parameter.
#pragma warning disable CA2100
            command.CommandText = sql.ToString();
#pragma warning restore CA2100

            var results = new List<ActivityEntry>();
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(Read(reader));
            }

            return results;
        }
        catch (SqliteException ex)
        {
            throw Failure("Activity.NotRead", ex);
        }
    }

    public async Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM activity WHERE ts < $cutoff;";
            command.Parameters.AddWithValue("$cutoff", olderThan.UtcTicks);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw Failure("Activity.NotPruned", ex);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Releases pooled connections, so the file is closed and can be moved or deleted.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        _initGate.Dispose();
        _writeGate.Dispose();
    }

    internal static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string? Fold(string? value) => value?.ToUpperInvariant();

    private static ActivityEntry Read(SqliteDataReader reader)
    {
        var utc = new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero);
        return new ActivityEntry
        {
            Id = Guid.Parse(reader.GetString(0)),
            Timestamp = utc.ToOffset(TimeSpan.FromMinutes(reader.GetInt32(2))),
            Client = reader.GetString(3),
            SessionId = reader.GetString(4),
            Tool = reader.GetString(5),
            Profile = reader.IsDBNull(6) ? null : reader.GetString(6),
            Statement = reader.IsDBNull(7) ? null : reader.GetString(7),
            ParametersJson = reader.IsDBNull(8) ? null : reader.GetString(8),
            RowCount = reader.IsDBNull(9) ? null : reader.GetInt64(9),
            ElapsedMs = reader.GetInt64(10),
            Error = reader.IsDBNull(11) ? null : ParseError(reader.GetString(11)),
            Message = reader.IsDBNull(12) ? null : reader.GetString(12),
            ArgumentsJson = reader.IsDBNull(13) ? null : reader.GetString(13),
            Origin = reader.IsDBNull(14) ? null : ActivitySchema.OriginFromText(reader.GetString(14)),
            HttpStatus = reader.IsDBNull(15) ? null : reader.GetInt32(15),
        };
    }

    /// <summary>An error code this build does not know (written by a newer one) reads as <see cref="ErrorCode.Internal"/>.</summary>
    private static ErrorCode ParseError(string wire) =>
        ErrorsByWire.TryGetValue(wire, out var code) ? code : ErrorCode.Internal;

    private static bool IsCorrupt(SqliteException ex) =>
        ex.SqliteErrorCode is SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB;

    /// <summary>The failure for <paramref name="message"/> (Activity.NotWritten and the like), with the reason in words.</summary>
    private static LocalMcpException Failure(string message, SqliteException ex)
    {
        var reason = ex.SqliteErrorCode switch
        {
            SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED => CoreText.Message("Activity.Locked"),
            SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB => CoreText.Message("Activity.Corrupt"),
            SQLitePCL.raw.SQLITE_FULL => CoreText.Message("Activity.DiskFull"),
            SQLitePCL.raw.SQLITE_READONLY or SQLitePCL.raw.SQLITE_CANTOPEN or SQLitePCL.raw.SQLITE_PERM => CoreText.Message("Activity.ReadOnly"),
            _ => CoreText.Message("Activity.SqliteError", ex.SqliteErrorCode),
        };
        return CoreText.Error(ErrorCode.Internal, ex, message, reason);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized)
        {
            return;
        }

        await _initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            try
            {
                Migrate();
            }
            catch (SqliteException ex) when (IsCorrupt(ex))
            {
                Quarantine();
                Migrate();
            }

            _initialized = true;
        }
        catch (SqliteException ex)
        {
            throw Failure("Activity.NotOpened", ex);
        }
        finally
        {
            _initGate.Release();
        }
    }

    private void Migrate()
    {
        using var connection = Open();
        ActivitySchema.Migrate(connection);
    }

    private void Quarantine()
    {
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection);
        }

        var stamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var target = FilePath + ".corrupt-" + stamp;
        if (File.Exists(target))
        {
            target += "-" + Guid.NewGuid().ToString("N");
        }

        File.Move(FilePath, target);
        if (File.Exists(FilePath + "-wal"))
        {
            File.Move(FilePath + "-wal", target + "-wal");
        }

        File.Delete(FilePath + "-shm");
        QuarantinedFilePath = target;
        LogQuarantined(_logger, target);
    }

    private void RaiseAppended(ActivityEntry entry)
    {
        var handlers = Appended;
        if (handlers is null)
        {
            return;
        }

        // The entry is already stored, so a failing subscriber (e.g. the UI) must not turn
        // the append, and with it the caller's tool call, into a failure.
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<ActivityEntry>>())
        {
            try
            {
                handler(this, entry);
            }
#pragma warning disable CA1031 // Subscriber code is arbitrary; its failure is logged, not propagated.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogSubscriberFailed(_logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The activity log was corrupt and has been moved to {Path}; a new log was started.")]
    private static partial void LogQuarantined(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "An Appended handler of the activity log threw.")]
    private static partial void LogSubscriberFailed(ILogger logger, Exception exception);
}
