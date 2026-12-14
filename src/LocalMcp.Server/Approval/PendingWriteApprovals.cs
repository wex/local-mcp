using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Server.Approval;

/// <summary>
/// Wait, then retry, for a remote client's <c>db_exec</c> (PLAN 7e). The first call opens the
/// approval prompt with its own lifetime of <see cref="RemoteWriteWait.PendingLifetime"/>, and
/// waits for the answer as long as the call's time cap allows (<see cref="RemoteWriteWait.WaitAt"/>).
/// Unanswered, the call fails with <see cref="ErrorCode.ApprovalPending"/> and the prompt stays
/// open. A later identical call (same principal, profile, statement and parameters, from any of
/// the client's MCP sessions; for an API write the same source, method, URL, headers and body, or
/// GraphQL document, operation and variables, PLAN 7g) joins it: it waits the same way, or uses the answer already given.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Allow lets exactly one identical call run: the first call to see it consumes it, and the
/// next identical call asks again. An unused approval lapses at the prompt's deadline.</item>
/// <item>Deny: the next identical call fails with <see cref="ErrorCode.ApprovalDenied"/>, and the
/// entry is gone.</item>
/// <item>Expiry closes the prompt; the next identical call fails with
/// <see cref="ErrorCode.ApprovalTimeout"/>. Denied and expired entries are kept for another
/// <see cref="RemoteWriteWait.PendingLifetime"/> so the retry can be told.</item>
/// <item>A principal's entries end, their prompts closed, when its policy loses writes, when
/// remote access is turned off, and when its remote token or OAuth grant is revoked (the stores'
/// <c>Changed</c> events).</item>
/// </list>
/// The caller (<see cref="WriteGate"/>) runs every check (profile, write mode, policy, validation)
/// before each call reaches the registry, so a change in the app between the calls wins.
/// </remarks>
internal sealed partial class PendingWriteApprovals : IDisposable
{
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _time;
    private readonly ClientPolicies? _policies;
    private readonly IClientPolicyStore? _policyStore;
    private readonly IRemoteAccessSettings? _remoteAccess;
    private readonly IClientTokenStore? _tokens;
    private readonly IOAuthClientStore? _oauthClients;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<Key, Entry> _entries = [];
    private int _waiting;
    private bool _disposed;

    public PendingWriteApprovals(
        IApprovalService approvals,
        TimeProvider time,
        ClientPolicies? policies = null,
        IEnumerable<IClientPolicyStore>? policyStores = null,
        IEnumerable<IRemoteAccessSettings>? remoteAccess = null,
        IEnumerable<IClientTokenStore>? tokens = null,
        IEnumerable<IOAuthClientStore>? oauthClients = null,
        ILogger<PendingWriteApprovals>? logger = null)
    {
        _approvals = approvals;
        _time = time;
        _policies = policies;
        _policyStore = policyStores?.LastOrDefault();
        _remoteAccess = remoteAccess?.LastOrDefault();
        _tokens = tokens?.LastOrDefault();
        _oauthClients = oauthClients?.LastOrDefault();
        _logger = logger ?? NullLogger<PendingWriteApprovals>.Instance;

        Subscribe(subscribe: true);
    }

    /// <summary>Raised after an access check that ran because a store changed (for tests). Never throws to the store.</summary>
    internal event EventHandler? AccessChecked;

    /// <summary>Entries held: open prompts, and answers not yet used or reported.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                Sweep(_time.GetUtcNow());
                return _entries.Count;
            }
        }
    }

    /// <summary>Entries whose prompt has not been answered or closed yet.</summary>
    public int OpenPrompts
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values.Count(e => !e.Done.Task.IsCompleted);
            }
        }
    }

    /// <summary>Calls waiting for an answer right now (for tests: the wait's timer exists).</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// Returns when the user allowed this write (in this call's wait, or before it); throws
    /// otherwise: <see cref="ErrorCode.ApprovalPending"/> (unanswered, ask again with the same
    /// call), <see cref="ErrorCode.ApprovalDenied"/>, <see cref="ErrorCode.ApprovalTimeout"/>, or
    /// <see cref="ErrorCode.NotAllowedForClient"/> when the prompt was withdrawn because the
    /// client's access changed. Cancelling <paramref name="cancellationToken"/> ends this call's
    /// wait only; the prompt stays open.
    /// </summary>
    /// <param name="wait">The principal and the call's time cap.</param>
    /// <param name="profileId">The profile's id (names can change; the id cannot).</param>
    /// <param name="request">What the user is asked; its profile is the canonical name. Deadline and RunsOnRetry are set here.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns><see cref="WriteAuthorization.ApprovedOnRetry"/> when the prompt was opened by an earlier call, else <see cref="WriteAuthorization.Approved"/>.</returns>
    public Task<WriteAuthorization> AuthorizeAsync(RemoteWriteWait wait, Guid profileId, ApprovalRequest request, CancellationToken cancellationToken) =>
        AuthorizeAsync(wait, profileId, request, retryKey: null, cancellationToken);

    /// <summary>
    /// As <see cref="AuthorizeAsync(RemoteWriteWait, Guid, ApprovalRequest, CancellationToken)"/>
    /// for any kind of write (PLAN 7g): a SQL statement on a profile, an HTTP request or a GraphQL
    /// mutation to an API source. The key is the principal, the kind, the profile's or source's id,
    /// the statement (for HTTP the method and the display URL with its query; for GraphQL the
    /// document), the canonical parameters (the body or form, the variables) and
    /// <paramref name="retryKey"/>.
    /// </summary>
    /// <param name="wait">The principal and the call's time cap.</param>
    /// <param name="sourceId">The profile's or API source's id.</param>
    /// <param name="request">What the user is asked.</param>
    /// <param name="retryKey">What else an identical retry repeats (the agent's headers, a GraphQL operation name), or null.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns><see cref="WriteAuthorization.ApprovedOnRetry"/> when the prompt was opened by an earlier call, else <see cref="WriteAuthorization.Approved"/>.</returns>
    public Task<WriteAuthorization> AuthorizeAsync(RemoteWriteWait wait, Guid sourceId, ApprovalRequest request, string? retryKey, CancellationToken cancellationToken) =>
        AuthorizeAsync(wait, sourceId, request, retryKey, clock: null, cancellationToken);

    /// <summary>
    /// As <see cref="AuthorizeAsync(RemoteWriteWait, Guid, ApprovalRequest, string?, CancellationToken)"/>,
    /// measuring on <paramref name="clock"/> the time this call waits for the user's answer
    /// (PLAN 7i); a call that finds the answer already given waits for nothing.
    /// </summary>
    /// <param name="wait">The principal and the call's time cap.</param>
    /// <param name="sourceId">The profile's or API source's id.</param>
    /// <param name="request">What the user is asked.</param>
    /// <param name="retryKey">What else an identical retry repeats, or null.</param>
    /// <param name="clock">Where the wait is measured, or null.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns><see cref="WriteAuthorization.ApprovedOnRetry"/> when the prompt was opened by an earlier call, else <see cref="WriteAuthorization.Approved"/>.</returns>
    public async Task<WriteAuthorization> AuthorizeAsync(RemoteWriteWait wait, Guid sourceId, ApprovalRequest request, string? retryKey, ApprovalClock? clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(request);
        var key = new Key(wait.PrincipalId, request.Kind, sourceId, request.Statement, CanonicalJson.Of(request.ParametersJson), retryKey ?? string.Empty);

        while (true)
        {
            Entry entry;
            bool joined;
            bool open = false;
            Task? delay = null;
            CancellationTokenSource? stopDelay = null;
            var now = _time.GetUtcNow();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Sweep(now);
                joined = _entries.TryGetValue(key, out var existing);
                if (existing is null)
                {
                    var deadline = now + RemoteWriteWait.PendingLifetime;
                    entry = new Entry(key, request with { Deadline = deadline, RunsOnRetry = true }, deadline, new CancellationTokenSource(RemoteWriteWait.PendingLifetime, _time));
                    _entries[key] = entry;
                    open = true;
                }
                else
                {
                    entry = existing;
                }

                // Created before the prompt opens, so the wait's timer exists once anyone sees the prompt.
                var budget = wait.WaitAt(now);
                if (!entry.Done.Task.IsCompleted && budget > TimeSpan.Zero)
                {
                    stopDelay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    delay = Task.Delay(budget, _time, stopDelay.Token);
                    Interlocked.Increment(ref _waiting);
                }
            }

            if (open)
            {
                LogOpened(entry.Request.Client, entry.Request.Profile);
                _ = RunPromptAsync(entry);
            }

            if (delay is not null)
            {
                try
                {
                    using (clock?.Begin())
                    {
                        await Task.WhenAny(entry.Done.Task, delay).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _waiting);
                    await stopDelay!.CancelAsync().ConfigureAwait(false);
                    stopDelay.Dispose();
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            if (!entry.Done.Task.IsCompleted)
            {
                throw Pending(entry, _time.GetUtcNow());
            }

            lock (_gate)
            {
                var current = _entries.TryGetValue(key, out var held) && ReferenceEquals(held, entry);
                switch (entry.Done.Task.Result)
                {
                    case Outcome.Allowed when current && !entry.Consumed:
                        // One run per approval: the next identical call asks again.
                        entry.Consumed = true;
                        _entries.Remove(key);
                        return joined ? WriteAuthorization.ApprovedOnRetry : WriteAuthorization.Approved;

                    case Outcome.Allowed:
                        // Another identical call used this approval first: ask again.
                        continue;

                    case Outcome.Denied:
                        Forget(entry, current);
                        throw new LocalMcpException(ErrorCode.ApprovalDenied, ApprovalTexts.PendingDenied(request.Kind));

                    case Outcome.Expired:
                        Forget(entry, current);
                        throw new LocalMcpException(ErrorCode.ApprovalTimeout, ApprovalTexts.Expired(request.Kind, RemoteWriteWait.PendingLifetime));

                    case Outcome.Withdrawn:
                        Forget(entry, current);
                        throw new LocalMcpException(ErrorCode.NotAllowedForClient, ApprovalTexts.Withdrawn(request.Kind));

                    default:
                        Forget(entry, current);
                        throw entry.Error as LocalMcpException
                            ?? new LocalMcpException(ErrorCode.Internal, $"The approval prompt could not be shown, so the {ApprovalTexts.Noun(request.Kind)} was not {(request.Kind == ApprovalKind.Sql ? "run" : "sent")}.", entry.Error);
                }
            }
        }
    }

    /// <summary>The <see cref="ErrorCode.ApprovalPending"/> error: what the agent must do next.</summary>
    private static LocalMcpException Pending(Entry entry, DateTimeOffset now)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling((entry.Deadline - now).TotalMinutes));
        return new LocalMcpException(ErrorCode.ApprovalPending, ApprovalTexts.Pending(entry.Request.Kind, minutes));
    }

    /// <summary>
    /// Ends the entries of every principal <paramref name="ends"/> selects: open prompts close
    /// (a call waiting on one fails as withdrawn), and given answers are dropped.
    /// </summary>
    public void EndWhere(Func<Guid, bool> ends)
    {
        ArgumentNullException.ThrowIfNull(ends);
        List<Entry> closing = [];
        lock (_gate)
        {
            foreach (var (key, entry) in _entries.Where(e => ends(e.Key.Principal)).ToList())
            {
                _entries.Remove(key);
                if (!entry.Done.Task.IsCompleted)
                {
                    entry.Withdrawn = true;
                    closing.Add(entry);
                }
            }
        }

        foreach (var entry in closing)
        {
            LogWithdrawn(entry.Request.Client, entry.Request.Profile);
            Cancel(entry);
        }
    }

    public void Dispose()
    {
        List<Entry> open;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            open = _entries.Values.Where(e => !e.Done.Task.IsCompleted).ToList();
            foreach (var entry in open)
            {
                entry.Withdrawn = true;
            }

            _entries.Clear();
        }

        Subscribe(subscribe: false);

        foreach (var entry in open)
        {
            Cancel(entry);
        }
    }

    /// <summary>
    /// Ends the entries of principals that may no longer write: remote access off, a policy
    /// without writes (a revoked client's policy is removed, which leaves none), or a remote
    /// token or OAuth client that no longer exists.
    /// </summary>
    internal async Task CheckAccessAsync()
    {
        HashSet<Guid> principals;
        lock (_gate)
        {
            principals = _entries.Keys.Select(k => k.Principal).ToHashSet();
        }

        if (principals.Count == 0)
        {
            return;
        }

        if (_remoteAccess is { Current.Enabled: false })
        {
            EndWhere(_ => true);
            return;
        }

        if (_policies is not null)
        {
            EndWhere(p => principals.Contains(p) && !_policies.ForRemote(p).AllowsTool(Tools.DbExecTool.Name));
        }

        if (_tokens is not null)
        {
            var known = (await _tokens.ListAsync().ConfigureAwait(false))
                .Where(t => t.Kind == ClientTokenKind.Remote)
                .Select(t => t.Id)
                .ToHashSet();
            if (_oauthClients is not null)
            {
                known.UnionWith((await _oauthClients.ListAsync().ConfigureAwait(false)).Select(c => c.Id));
            }

            EndWhere(p => principals.Contains(p) && !known.Contains(p));
        }
    }

    private void Subscribe(bool subscribe)
    {
        EventHandler handler = OnAccessChanged;
        if (_policyStore is not null)
        {
            if (subscribe)
            {
                _policyStore.Changed += handler;
            }
            else
            {
                _policyStore.Changed -= handler;
            }
        }

        if (_remoteAccess is not null)
        {
            if (subscribe)
            {
                _remoteAccess.Changed += handler;
            }
            else
            {
                _remoteAccess.Changed -= handler;
            }
        }

        if (_tokens is not null)
        {
            if (subscribe)
            {
                _tokens.Changed += handler;
            }
            else
            {
                _tokens.Changed -= handler;
            }
        }

        if (_oauthClients is not null)
        {
            if (subscribe)
            {
                _oauthClients.Changed += handler;
            }
            else
            {
                _oauthClients.Changed -= handler;
            }
        }
    }

    private void OnAccessChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || _entries.Count == 0)
            {
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await CheckAccessAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A store's event must not crash the app; the failure is logged.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCheckFailed(ex);
            }

            AccessChecked?.Invoke(this, EventArgs.Empty);
        });
    }

    private async Task RunPromptAsync(Entry entry)
    {
        Outcome outcome;
        Exception? error = null;
        try
        {
            var decision = await _approvals.RequestAsync(entry.Request, entry.Prompt.Token).ConfigureAwait(false);
            // A write never offers "for this session"; an answer that says so still allows this one (Control.cs).
            outcome = decision is ApprovalDecision.Allow or ApprovalDecision.AllowForSession ? Outcome.Allowed : Outcome.Denied;
        }
        catch (OperationCanceledException)
        {
            outcome = entry.Withdrawn ? Outcome.Withdrawn : Outcome.Expired;
        }
#pragma warning disable CA1031 // Any failure to show the prompt ends the entry; waiting calls report it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogPromptFailed(ex);
            (outcome, error) = (Outcome.Failed, ex);
        }

        lock (_gate)
        {
            entry.Error = error;
            entry.Prompt.Dispose();
            entry.Disposed = true;
        }

        entry.Done.TrySetResult(outcome);
    }

    private static void Cancel(Entry entry)
    {
        try
        {
            if (!entry.Disposed)
            {
                entry.Prompt.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Answered meanwhile.
        }
    }

    private void Forget(Entry entry, bool current)
    {
        if (current)
        {
            _entries.Remove(entry.Key);
        }
    }

    /// <summary>Drops approvals past their deadline, and denials and expiries no retry came for.</summary>
    private void Sweep(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries.ToList())
        {
            if (!entry.Done.Task.IsCompleted)
            {
                continue;
            }

            var keepUntil = entry.Done.Task.Result switch
            {
                Outcome.Allowed => entry.Deadline,
                Outcome.Denied or Outcome.Expired => entry.Deadline + RemoteWriteWait.PendingLifetime,
                _ => DateTimeOffset.MinValue,
            };
            if (now >= keepUntil)
            {
                _entries.Remove(key);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A remote write by {Client} on profile {Profile} waits for approval.")]
    private partial void LogOpened(string client, string profile);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pending approval of a remote write by {Client} on profile {Profile} was withdrawn: the client's access changed.")]
    private partial void LogWithdrawn(string client, string profile);

    [LoggerMessage(Level = LogLevel.Error, Message = "The approval prompt of a remote write could not be shown.")]
    private partial void LogPromptFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not check the pending remote approvals after an access change.")]
    private partial void LogCheckFailed(Exception exception);

    private enum Outcome
    {
        Allowed,
        Denied,
        Expired,
        Withdrawn,
        Failed,
    }

    private sealed record Key(Guid Principal, ApprovalKind Kind, Guid Source, string Statement, string Parameters, string Extra);

    private sealed class Entry
    {
        internal Entry(Key key, ApprovalRequest request, DateTimeOffset deadline, CancellationTokenSource prompt)
        {
            Key = key;
            Request = request;
            Deadline = deadline;
            Prompt = prompt;
        }

        public Key Key { get; }

        public ApprovalRequest Request { get; }

        public DateTimeOffset Deadline { get; }

        /// <summary>The prompt's own lifetime; cancelled at the deadline or when the entry is withdrawn.</summary>
        public CancellationTokenSource Prompt { get; }

        public TaskCompletionSource<Outcome> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? Error { get; set; }

        public bool Consumed { get; set; }

        public bool Withdrawn { get; set; }

        public bool Disposed { get; set; }
    }
}
