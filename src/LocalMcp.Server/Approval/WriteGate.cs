using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Approval;

/// <summary>
/// Decides whether a writing statement may run (SPEC 7.2), by the profile's write mode:
/// <see cref="WriteMode.Never"/> fails with <see cref="ErrorCode.WriteNotAllowed"/>,
/// <see cref="WriteMode.Ask"/> asks the user through <see cref="IApprovalService"/> and waits
/// at most <see cref="ApprovalTimeout"/>, <see cref="WriteMode.Allow"/> lets it through.
/// Used by <c>db_exec</c> and, from Wave 2, by writing scripts.
/// </summary>
internal sealed class WriteGate
{
    private readonly IProfileStore _profiles;
    private readonly IApprovalService _approvals;
    private readonly TimeProvider _time;

    public WriteGate(IProfileStore profiles, IApprovalService approvals, TimeProvider time)
    {
        _profiles = profiles;
        _approvals = approvals;
        _time = time;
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
    public async Task AuthorizeAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await _profiles.FindAsync(request.Profile, cancellationToken).ConfigureAwait(false);
        if (profile is not { EnabledForAgents: true })
        {
            throw UnknownProfile(request.Profile);
        }

        switch (profile.WriteMode)
        {
            case WriteMode.Allow:
                return;

            case WriteMode.Ask:
                await AskAsync(request with { Profile = profile.Name }, cancellationToken).ConfigureAwait(false);
                return;

            default:
                throw new LocalMcpException(
                    ErrorCode.WriteNotAllowed,
                    $"Profile '{profile.Name}' does not allow writes (write mode 'never'). Only the user can change this, in the local-mcp app.");
        }
    }

    internal static LocalMcpException UnknownProfile(string name) => new(
        ErrorCode.UnknownProfile,
        $"There is no profile named '{name}' available to agents. Call list_profiles to see the available profiles.");

    private async Task AskAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(ApprovalTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        ApprovalDecision decision;
        try
        {
            decision = await _approvals.RequestAsync(request, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(
                ErrorCode.ApprovalTimeout,
                $"The user did not answer the approval prompt within {ApprovalTimeout.TotalMinutes:0} minutes, so the statement was not run.");
        }

        if (decision != ApprovalDecision.Allow)
        {
            throw new LocalMcpException(ErrorCode.ApprovalDenied, "The user denied this statement; it was not run.");
        }
    }
}
