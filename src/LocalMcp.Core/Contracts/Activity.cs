namespace LocalMcp.Core.Contracts;

/// <summary>
/// One tool call, as recorded in the activity log (SPEC 7.3). Result data is never stored.
/// </summary>
public sealed record ActivityEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>The bridge's client label (display only).</summary>
    public required string Client { get; init; }

    public required string SessionId { get; init; }

    /// <summary>How the session reached the app; null in entries written before Wave 5.</summary>
    public ClientOrigin? Origin { get; init; }

    /// <summary>MCP tool name, e.g. <c>db_query</c>.</summary>
    public required string Tool { get; init; }

    public string? Profile { get; init; }

    /// <summary>SQL text or script source, if the tool had one.</summary>
    public string? Statement { get; init; }

    /// <summary>Parameters as a JSON array, if any.</summary>
    public string? ParametersJson { get; init; }

    /// <summary>
    /// The call's other arguments as a JSON object (table, schema, path, script name, ...),
    /// for tools whose input is not one SQL statement. Null when there are none.
    /// </summary>
    public string? ArgumentsJson { get; init; }

    public long? RowCount { get; init; }

    /// <summary>The HTTP status an API answered with (PLAN 7g); null for other tools and entries written before Wave 9.</summary>
    public int? HttpStatus { get; init; }

    public long ElapsedMs { get; init; }

    /// <summary>Null on success; the error code otherwise.</summary>
    public ErrorCode? Error { get; init; }

    /// <summary>Error message on failure (already redacted).</summary>
    public string? Message { get; init; }
}

/// <summary>Filter for <see cref="IActivityLog.QueryAsync"/>. Null fields do not filter. Newest first.</summary>
public sealed record ActivityFilter
{
    /// <summary>Inclusive; compared as points in time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Inclusive; compared as points in time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Exact match.</summary>
    public string? Client { get; init; }

    /// <summary>Exact match.</summary>
    public string? Tool { get; init; }

    /// <summary>Exact match; entries without an origin never match a non-null filter.</summary>
    public ClientOrigin? Origin { get; init; }

    /// <summary>Case-insensitive, like profile names.</summary>
    public string? Profile { get; init; }

    public bool FailuresOnly { get; init; }

    /// <summary>Free text matched against the statement and the arguments JSON, case-insensitive. Null or empty does not filter.</summary>
    public string? Text { get; init; }

    /// <summary>Maximum entries returned; 0 returns none, negative is invalid.</summary>
    public int Limit { get; init; } = 500;
}

/// <summary>Activity log on a local SQLite file (WP 1F). Safe for concurrent use.</summary>
public interface IActivityLog
{
    /// <summary>Stores the entry and then raises <see cref="Appended"/>.</summary>
    /// <exception cref="LocalMcpException">
    /// <see cref="ErrorCode.Internal"/> when the entry cannot be stored (file locked after the
    /// busy timeout, corrupt, disk full); the entry is not stored and <see cref="Appended"/> is
    /// not raised. Callers log this and still return their own result.
    /// </exception>
    Task AppendAsync(ActivityEntry entry, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ActivityEntry>> QueryAsync(ActivityFilter filter, CancellationToken cancellationToken = default);

    /// <summary>Deletes entries older than <paramref name="olderThan"/>. Returns how many were deleted.</summary>
    Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default);

    /// <summary>
    /// Raised after an entry is appended, on the appending thread. Handler exceptions are
    /// logged and do not fail the append.
    /// </summary>
    event EventHandler<ActivityEntry>? Appended;
}
