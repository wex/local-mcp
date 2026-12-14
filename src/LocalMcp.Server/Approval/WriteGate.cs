using System.Text.Json;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Approval;

/// <summary>
/// Decides whether a writing statement may run (SPEC 7.2), by the profile's write mode:
/// <see cref="WriteMode.Never"/> fails with <see cref="ErrorCode.WriteNotAllowed"/>,
/// <see cref="WriteMode.Ask"/> asks the user through <see cref="IApprovalService"/> and waits
/// at most <see cref="ApprovalTimeout"/>, <see cref="WriteMode.Allow"/> lets it through.
/// Used by <c>db_exec</c> and by writing scripts, and with <see cref="AuthorizeApiAsync"/> by the
/// API tools for HTTP writes and GraphQL mutations (PLAN 7g). A saved script the user marked "allow writes
/// without asking" passes a <see cref="WritePreApproval"/>, which skips only the prompt.
/// A request with <see cref="ClientOrigin.Remote"/> always asks: <see cref="WriteMode.Allow"/>
/// is treated as <see cref="WriteMode.Ask"/> and a pre-approval is ignored (decision 0001,
/// 4.6). Whether a remote client may write at all is its policy's question, checked by the
/// callers before they come here. A remote request does not wait two minutes, which would
/// outlast the client's time cap: it waits as a <see cref="RemoteWriteWait"/> says (PLAN 7e),
/// for <c>db_exec</c> through <see cref="PendingWriteApprovals"/> (wait, then retry), for a
/// script's write in the short window only. A script host passes an <see cref="ApprovalClock"/>,
/// on which only the time spent waiting for the user's answer is measured (PLAN 7i).
/// </summary>
internal sealed class WriteGate
{
    private readonly IProfileStore _profiles;
    private readonly IApprovalService _approvals;
    private readonly ISqlPreparer _preparer;
    private readonly TimeProvider _time;
    private readonly PendingWriteApprovals _pending;

    /// <param name="profiles">Where the profile is looked up at every call.</param>
    /// <param name="approvals">Shows the prompt.</param>
    /// <param name="preparer">Validates the statement before anyone is asked.</param>
    /// <param name="time">The clock of every wait.</param>
    /// <param name="pending">The registry of remote writes that wait for a retry; one of its own when not given.</param>
    public WriteGate(IProfileStore profiles, IApprovalService approvals, ISqlPreparer preparer, TimeProvider time, PendingWriteApprovals? pending = null)
    {
        _profiles = profiles;
        _approvals = approvals;
        _preparer = preparer;
        _time = time;
        _pending = pending ?? new PendingWriteApprovals(approvals, time);
    }

    /// <summary>An unanswered approval is denied after this long (SPEC 7.2).</summary>
    public static TimeSpan ApprovalTimeout { get; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Returns when the write may run; throws <see cref="LocalMcpException"/> otherwise
    /// (<see cref="ErrorCode.UnknownProfile"/>, <see cref="ErrorCode.WriteNotAllowed"/>,
    /// <see cref="ErrorCode.ApprovalDenied"/>, <see cref="ErrorCode.ApprovalTimeout"/>).
    /// Cancelling <paramref name="cancellationToken"/> withdraws the prompt and surfaces as
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="request">What the user is asked to approve. Its <see cref="ApprovalRequest.Profile"/> is replaced by the profile's canonical name.</param>
    /// <param name="cancellationToken">The call's token.</param>
    public Task AuthorizeAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
        AuthorizeAsync(request, preApproval: null, cancellationToken);

    /// <summary>
    /// As <see cref="AuthorizeAsync(ApprovalRequest, CancellationToken)"/>, but with a saved
    /// script's standing approval: when <paramref name="preApproval"/> is given, a profile in
    /// <see cref="WriteMode.Ask"/> lets the write through without a prompt (the statement is
    /// still validated). <see cref="WriteMode.Never"/> still refuses. Ignored for a remote request.
    /// </summary>
    /// <param name="request">What the user would be asked to approve.</param>
    /// <param name="preApproval">The saved script's pre-approval; null for every other caller.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns>Why the write may run.</returns>
    public Task<WriteAuthorization> AuthorizeAsync(ApprovalRequest request, WritePreApproval? preApproval, CancellationToken cancellationToken) =>
        AuthorizeAsync(request, preApproval, remoteWait: null, cancellationToken);

    /// <summary>
    /// As <see cref="AuthorizeAsync(ApprovalRequest, WritePreApproval?, CancellationToken)"/>,
    /// with how a remote request waits for the user (ignored for a local one). Without
    /// <paramref name="remoteWait"/> a remote request gets the short window with no known cap.
    /// A remote write can also fail with <see cref="ErrorCode.ApprovalPending"/> (only with
    /// <see cref="RemoteWriteWait.WaitsForRetry"/>) or <see cref="ErrorCode.NotAllowedForClient"/>
    /// (its pending prompt was withdrawn).
    /// </summary>
    /// <param name="request">What the user would be asked to approve.</param>
    /// <param name="preApproval">The saved script's pre-approval; null for every other caller.</param>
    /// <param name="remoteWait">The remote client and its call's time cap.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns>Why the write may run.</returns>
    public Task<WriteAuthorization> AuthorizeAsync(ApprovalRequest request, WritePreApproval? preApproval, RemoteWriteWait? remoteWait, CancellationToken cancellationToken) =>
        AuthorizeAsync(request, preApproval, remoteWait, clock: null, cancellationToken);

    /// <summary>
    /// As <see cref="AuthorizeAsync(ApprovalRequest, WritePreApproval?, RemoteWriteWait?, CancellationToken)"/>,
    /// measuring on <paramref name="clock"/> the time spent waiting for the user's answer (a
    /// script host's approval waits, PLAN 7i); nothing else counts.
    /// </summary>
    /// <param name="request">What the user would be asked to approve.</param>
    /// <param name="preApproval">The saved script's pre-approval; null for every other caller.</param>
    /// <param name="remoteWait">The remote client and its call's time cap.</param>
    /// <param name="clock">Where the wait is measured, or null.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns>Why the write may run.</returns>
    public async Task<WriteAuthorization> AuthorizeAsync(ApprovalRequest request, WritePreApproval? preApproval, RemoteWriteWait? remoteWait, ApprovalClock? clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await _profiles.FindAsync(request.Profile, cancellationToken).ConfigureAwait(false);
        if (profile is not { EnabledForAgents: true })
        {
            throw UnknownProfile(request.Profile);
        }

        // A remote client's write is always shown to the user: 'allow' asks, and a saved
        // script's standing approval does not apply (decision 0001, 4.6).
        var remote = request.Origin == ClientOrigin.Remote;
        var mode = remote && profile.WriteMode == WriteMode.Allow ? WriteMode.Ask : profile.WriteMode;
        if (remote)
        {
            preApproval = null;
        }

        switch (mode)
        {
            case WriteMode.Allow:
                Validate(profile, request);
                return WriteAuthorization.Allowed;

            case WriteMode.Ask:
                // Never ask the user about a statement that would be rejected anyway.
                Validate(profile, request);
                if (preApproval is not null)
                {
                    return WriteAuthorization.PreApproved;
                }

                if (remote)
                {
                    return await AskRemoteAsync(request with { Profile = profile.Name }, profile.Id, retryKey: null, remoteWait, clock, cancellationToken).ConfigureAwait(false);
                }

                await AskAsync(request with { Profile = profile.Name }, ApprovalTimeout, ApprovalTexts.LocalTimeout(request.Kind, ApprovalTimeout), clock, cancellationToken).ConfigureAwait(false);
                return WriteAuthorization.Approved;

            default:
                throw new LocalMcpException(
                    ErrorCode.WriteNotAllowed,
                    $"Profile '{profile.Name}' does not allow writes (write mode 'never'). Only the user can change this, in the local-mcp app.");
        }
    }

    /// <summary>
    /// A write to an API source (PLAN 7g): an HTTP request other than a read, or a GraphQL
    /// mutation, by the source's write mode, exactly as a statement by its profile's: 'never'
    /// fails with <see cref="ErrorCode.WriteNotAllowed"/>, 'ask' asks (two minutes for a local
    /// client; for a remote one as <paramref name="remoteWait"/> says, 'allow' asking too), 'allow'
    /// lets it through. The caller has already resolved <paramref name="source"/> for this call
    /// (enabled, on a remote client's policy) and checked the request, so nothing is asked about a
    /// request that would be refused.
    /// </summary>
    /// <param name="source">The API source as it is now.</param>
    /// <param name="request">What the user is asked: <see cref="ApprovalRequest.Kind"/> is <see cref="ApprovalKind.Http"/> or <see cref="ApprovalKind.GraphQl"/>; its profile is replaced by the source's name.</param>
    /// <param name="retryKey">
    /// What else, besides the statement and parameters of <paramref name="request"/>, an identical
    /// retry must repeat (the agent's headers, the GraphQL operation name), canonical; null for nothing.
    /// </param>
    /// <param name="preApproval">The saved script's pre-approval; null for every other caller.</param>
    /// <param name="remoteWait">The remote client and its call's time cap.</param>
    /// <param name="clock">Where the time spent waiting for the user's answer is measured, or null.</param>
    /// <param name="cancellationToken">The call's token.</param>
    /// <returns>Why the write may run.</returns>
    public async Task<WriteAuthorization> AuthorizeApiAsync(
        ApiSource source,
        ApprovalRequest request,
        string? retryKey,
        WritePreApproval? preApproval,
        RemoteWriteWait? remoteWait,
        ApprovalClock? clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Kind == ApprovalKind.Sql)
        {
            throw new ArgumentException("An API write is an HTTP request or a GraphQL mutation.", nameof(request));
        }

        var remote = request.Origin == ClientOrigin.Remote;
        var mode = remote && source.WriteMode == WriteMode.Allow ? WriteMode.Ask : source.WriteMode;
        if (remote)
        {
            preApproval = null;
        }

        request = request with { Profile = source.Name };
        switch (mode)
        {
            case WriteMode.Allow:
                return WriteAuthorization.Allowed;

            case WriteMode.Ask when preApproval is not null:
                return WriteAuthorization.PreApproved;

            case WriteMode.Ask when remote:
                return await AskRemoteAsync(request, source.Id, retryKey, remoteWait, clock, cancellationToken).ConfigureAwait(false);

            case WriteMode.Ask:
                await AskAsync(request, ApprovalTimeout, ApprovalTexts.LocalTimeout(request.Kind, ApprovalTimeout), clock, cancellationToken).ConfigureAwait(false);
                return WriteAuthorization.Approved;

            default:
                throw new LocalMcpException(
                    ErrorCode.WriteNotAllowed,
                    $"The API '{source.Name}' does not allow writes (write mode 'never'), so {(request.Kind == ApprovalKind.GraphQl ? "GraphQL mutations" : "requests other than reads")} are refused. Only the user can change this, in the local-mcp app.");
        }
    }

    /// <summary>
    /// Runs the statement through the lexer and checks the parameter count, so a statement
    /// that would fail with <see cref="ErrorCode.Usage"/> is rejected before any prompt.
    /// </summary>
    private void Validate(Profile profile, ApprovalRequest request)
    {
        var prepared = _preparer.Prepare(request.Statement, SqlDialects.ForKind(profile.Kind));
        var given = CountParameters(request.ParametersJson);
        if (given != prepared.ParameterCount)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"The statement has {prepared.ParameterCount} '?' placeholder(s) but {given} value(s) were given in 'params'.");
        }
    }

    private static int CountParameters(string parametersJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(parametersJson) ? "[]" : parametersJson);
        return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
    }

    internal static LocalMcpException UnknownProfile(string name) => new(
        ErrorCode.UnknownProfile,
        $"There is no profile named '{name}' available to agents. Call list_profiles to see the available profiles.");

    internal static readonly string NoTimeToAskMessage = ApprovalTexts.NoTimeToAsk(ApprovalKind.Sql);

    internal static string ShortWindowMessage(TimeSpan window) => ApprovalTexts.ShortWindow(ApprovalKind.Sql, window);

    /// <summary>
    /// A remote client's write: <c>db_exec</c> waits, then is pending for a retry; a script's
    /// write asks in the short window only and is denied when unanswered.
    /// </summary>
    /// <param name="request">What the user is asked.</param>
    /// <param name="sourceId">The profile's or API source's id (names can change; ids cannot).</param>
    /// <param name="retryKey">What else an identical retry repeats, or null.</param>
    /// <param name="remoteWait">The remote client and its call's time cap.</param>
    /// <param name="clock">Where the wait for the answer is measured, or null.</param>
    /// <param name="cancellationToken">The call's token.</param>
    private async Task<WriteAuthorization> AskRemoteAsync(ApprovalRequest request, Guid sourceId, string? retryKey, RemoteWriteWait? remoteWait, ApprovalClock? clock, CancellationToken cancellationToken)
    {
        var wait = remoteWait ?? RemoteWriteWait.ShortWindow(Guid.Empty, callEndsAt: null);
        if (wait.WaitsForRetry)
        {
            return await _pending.AuthorizeAsync(wait, sourceId, request, retryKey, clock, cancellationToken).ConfigureAwait(false);
        }

        var now = _time.GetUtcNow();
        var window = wait.WaitAt(now);
        if (window <= TimeSpan.Zero)
        {
            throw new LocalMcpException(ErrorCode.ApprovalTimeout, ApprovalTexts.NoTimeToAsk(request.Kind));
        }

        await AskAsync(request with { Deadline = now + window, RunsOnRetry = false }, window, ApprovalTexts.ShortWindow(request.Kind, window), clock, cancellationToken).ConfigureAwait(false);
        return WriteAuthorization.Approved;
    }

    /// <summary>Shows the prompt and waits for the answer; only this wait is measured on <paramref name="clock"/>.</summary>
    private async Task AskAsync(ApprovalRequest request, TimeSpan timeoutAfter, string timeoutMessage, ApprovalClock? clock, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(timeoutAfter, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        ApprovalDecision decision;
        try
        {
            using (clock?.Begin())
            {
                decision = await _approvals.RequestAsync(request, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.ApprovalTimeout, timeoutMessage);
        }

        // A write never offers "for this session"; an answer that says so still allows only this one.
        if (decision is not (ApprovalDecision.Allow or ApprovalDecision.AllowForSession))
        {
            throw new LocalMcpException(ErrorCode.ApprovalDenied, ApprovalTexts.Denied(request.Kind));
        }
    }
}
