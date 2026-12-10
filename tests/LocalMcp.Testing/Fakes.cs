using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>Records appended entries in memory; queries apply the filter roughly like the real log.</summary>
public sealed class RecordingActivityLog : IActivityLog
{
    private readonly ConcurrentQueue<ActivityEntry> _entries = new();

    public IReadOnlyList<ActivityEntry> Entries => _entries.ToArray();

    public event EventHandler<ActivityEntry>? Appended;

    public Task AppendAsync(ActivityEntry entry, CancellationToken cancellationToken = default)
    {
        _entries.Enqueue(entry);
        Appended?.Invoke(this, entry);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ActivityEntry>> QueryAsync(ActivityFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        IEnumerable<ActivityEntry> q = _entries;
        if (filter.From is { } from) q = q.Where(e => e.Timestamp >= from);
        if (filter.To is { } to) q = q.Where(e => e.Timestamp <= to);
        if (filter.Client is { } c) q = q.Where(e => e.Client == c);
        if (filter.Tool is { } t) q = q.Where(e => e.Tool == t);
        if (filter.Origin is { } origin) q = q.Where(e => e.Origin == origin);
        if (filter.Profile is { } p) q = q.Where(e => string.Equals(e.Profile, p, StringComparison.OrdinalIgnoreCase));
        if (filter.FailuresOnly) q = q.Where(e => e.Error is not null);
        if (!string.IsNullOrEmpty(filter.Text))
        {
            q = q.Where(e => e.Statement?.Contains(filter.Text, StringComparison.OrdinalIgnoreCase) == true
                || e.ArgumentsJson?.Contains(filter.Text, StringComparison.OrdinalIgnoreCase) == true);
        }


        // Newest first; same-time entries list the later append first, like the real log.
        var ordered = q
            .Select((entry, index) => (entry, index))
            .OrderByDescending(x => x.entry.Timestamp)
            .ThenByDescending(x => x.index)
            .Select(x => x.entry);
        return Task.FromResult<IReadOnlyList<ActivityEntry>>(ordered.Take(filter.Limit).ToList());
    }

    public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("RecordingActivityLog does not prune.");
}

/// <summary>
/// <see cref="IApprovalService"/> that answers with a fixed decision, or never answers
/// (<see cref="Hang"/>) so the caller's timeout path can be tested. Records every request.
/// </summary>
public sealed class ScriptedApprovalService : IApprovalService
{
    private readonly ConcurrentQueue<ApprovalRequest> _requests = new();

    public ApprovalDecision Decision { get; set; } = ApprovalDecision.Allow;

    public bool Hang { get; set; }

    public IReadOnlyList<ApprovalRequest> Requests => _requests.ToArray();

    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }

        return Decision;
    }
}

/// <summary>
/// <see cref="IQueryRunner"/> whose behaviour is set per test through the delegate
/// properties. Unset members throw <see cref="NotImplementedException"/>. Records requests.
/// </summary>
public sealed class FakeQueryRunner : IQueryRunner
{
    private readonly ConcurrentQueue<StatementRequest> _requests = new();

    public IReadOnlyList<StatementRequest> Requests => _requests.ToArray();

    public Func<StatementRequest, CancellationToken, Task<QueryResult>>? OnQuery { get; set; }

    public Func<StatementRequest, CancellationToken, Task<ExecResult>>? OnExec { get; set; }

    public Func<string, string?, CancellationToken, Task<IReadOnlyList<TableInfo>>>? OnListTables { get; set; }

    public Func<string, string, CancellationToken, Task<TableDescription>>? OnDescribe { get; set; }

    public Func<string, string?, RequestedLimits?, CancellationToken, Task<SchemaResult>>? OnSchema { get; set; }

    public Func<Profile, string?, CancellationToken, Task>? OnTestConnection { get; set; }

    /// <summary>Supplies the reader context for <see cref="StreamAsync"/>; the fake then calls the consumer with it.</summary>
    public Func<StreamRequest, CancellationToken, Task<StreamContext>>? OnStream { get; set; }

    public IReadOnlyList<StreamRequest> StreamRequests => _streamRequests.ToArray();

    private readonly ConcurrentQueue<StreamRequest> _streamRequests = new();

    public Task<QueryResult> QueryAsync(StatementRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return Require(OnQuery)(request, cancellationToken);
    }

    public Task<ExecResult> ExecAsync(StatementRequest request, CancellationToken cancellationToken)
    {
        _requests.Enqueue(request);
        return Require(OnExec)(request, cancellationToken);
    }

    public Task<IReadOnlyList<TableInfo>> ListTablesAsync(string profile, string? schema, CancellationToken cancellationToken) =>
        Require(OnListTables)(profile, schema, cancellationToken);

    public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) =>
        Require(OnDescribe)(profile, table, cancellationToken);

    public Task<SchemaResult> SchemaAsync(string profile, string? schema, RequestedLimits? limits, CancellationToken cancellationToken) =>
        Require(OnSchema)(profile, schema, limits, cancellationToken);

    public Task TestConnectionAsync(Profile profile, string? secret, CancellationToken cancellationToken) =>
        Require(OnTestConnection)(profile, secret, cancellationToken);

    public async Task<T> StreamAsync<T>(StreamRequest request, Func<StreamContext, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consume);
        _streamRequests.Enqueue(request);
        var context = await Require(OnStream)(request, cancellationToken).ConfigureAwait(false);
        return await consume(context, cancellationToken).ConfigureAwait(false);
    }

    private static T Require<T>(T? handler)
        where T : class =>
        handler ?? throw new NotImplementedException("Set the matching On... handler on FakeQueryRunner in this test.");
}

/// <summary>Ready-made profiles for tests.</summary>
public static class TestProfiles
{
    public static Profile Sqlite(string name = "local", string path = ":memory:", WriteMode writeMode = WriteMode.Never) => new()
    {
        Name = name,
        Kind = DatabaseKind.Sqlite,
        ConnectionString = $"Data Source={path}",
        WriteMode = writeMode,
        Description = "Test database.",
    };
}
