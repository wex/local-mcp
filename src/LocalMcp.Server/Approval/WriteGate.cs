using System.Text.Json;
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
    private readonly ISqlPreparer _preparer;
    private readonly TimeProvider _time;

    public WriteGate(IProfileStore profiles, IApprovalService approvals, ISqlPreparer preparer, TimeProvider time)
    {
        _profiles = profiles;
        _approvals = approvals;
        _preparer = preparer;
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
                Validate(profile, request);
                return;

            case WriteMode.Ask:
                // Never ask the user about a statement that would be rejected anyway.
                Validate(profile, request);
                await AskAsync(request with { Profile = profile.Name }, cancellationToken).ConfigureAwait(false);
                return;

            default:
                throw new LocalMcpException(
                    ErrorCode.WriteNotAllowed,
                    $"Profile '{profile.Name}' does not allow writes (write mode 'never'). Only the user can change this, in the local-mcp app.");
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
