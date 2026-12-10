using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Policy;

/// <summary>
/// A remote session's view of <see cref="IQueryRunner"/> (from
/// <see cref="ClientPolicies.Queries"/>): before each call it reads the policy, refuses a
/// profile outside it exactly like a missing one (the pipeline resolves the profile first, so
/// the order of checks is the same), applies the caps to the call's limits and refuses writes
/// the policy does not allow. Used by the db_* tools and by script hosts.
/// </summary>
internal sealed class PolicyQueryRunner : IQueryRunner
{
    private readonly IQueryRunner _inner;
    private readonly Func<SessionPolicy> _policy;

    public PolicyQueryRunner(IQueryRunner inner, Func<SessionPolicy> policy)
    {
        _inner = inner;
        _policy = policy;
    }

    public async Task<QueryResult> QueryAsync(StatementRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var policy = _policy();
        policy.CheckProfile(request.Profile);
        return await _inner.QueryAsync(request with { Limits = policy.Cap(request.Limits) }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExecResult> ExecAsync(StatementRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var policy = _policy();
        policy.CheckWrites();
        policy.CheckProfile(request.Profile);
        return await _inner.ExecAsync(request with { Limits = policy.Cap(request.Limits) }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(string profile, string? schema, CancellationToken cancellationToken)
    {
        _policy().CheckProfile(profile);
        return await _inner.ListTablesAsync(profile, schema, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken)
    {
        _policy().CheckProfile(profile);
        return await _inner.DescribeAsync(profile, table, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SchemaResult> SchemaAsync(string profile, string? schema, RequestedLimits? limits, CancellationToken cancellationToken)
    {
        var policy = _policy();
        policy.CheckProfile(profile);
        return await _inner.SchemaAsync(profile, schema, policy.Cap(limits), cancellationToken).ConfigureAwait(false);
    }

    public async Task<T> StreamAsync<T>(StreamRequest request, Func<StreamContext, CancellationToken, Task<T>> consume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var policy = _policy();
        policy.CheckProfile(request.Profile);
        var timeout = policy.Cap(new RequestedLimits(Timeout: request.Timeout))?.Timeout;
        return await _inner.StreamAsync(request with { Timeout = timeout }, consume, cancellationToken).ConfigureAwait(false);
    }

    // Connection tests come from the app's profile page, never from a session.
    public Task TestConnectionAsync(Profile profile, string? secret, CancellationToken cancellationToken) =>
        _inner.TestConnectionAsync(profile, secret, cancellationToken);

    public Task TestConnectionAsync(Profile profile, ProfileSecrets secrets, CancellationToken cancellationToken) =>
        _inner.TestConnectionAsync(profile, secrets, cancellationToken);
}
