namespace LocalMcp.Core.Contracts;

/// <summary>What the user is asked to approve (SPEC 7.2).</summary>
/// <param name="Client">Client label of the session.</param>
/// <param name="SessionId">MCP session the call belongs to.</param>
/// <param name="Tool">Tool that asks, e.g. <c>db_exec</c> or <c>run_js</c>.</param>
/// <param name="Profile">Profile the statement runs against.</param>
/// <param name="Statement">SQL text exactly as it will be sent (before placeholder rewriting).</param>
/// <param name="ParametersJson">Parameters as a JSON array.</param>
/// <param name="Origin">How the session reached the app; the prompt marks remote clients.</param>
public sealed record ApprovalRequest(
    string Client,
    string SessionId,
    string Tool,
    string Profile,
    string Statement,
    string ParametersJson,
    ClientOrigin Origin = ClientOrigin.Pipe);

public enum ApprovalDecision
{
    Allow,
    Deny,
}

/// <summary>
/// Shows an approval prompt and waits for the user (UI side: WP 1K). The server applies the
/// two-minute timeout by cancelling the token; the implementation must then close the
/// prompt and throw <see cref="OperationCanceledException"/>.
/// </summary>
public interface IApprovalService
{
    Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Told when an MCP session ends, e.g. so the session's workspace can be deleted. Register
/// with <c>TryAddEnumerable</c>; the server calls every observer after the session's
/// connection closes. Implementations must not throw.
/// </summary>
public interface ISessionObserver
{
    ValueTask SessionEndedAsync(string sessionId);
}

/// <summary>
/// The pause switch (SPEC 4.2). While paused every tool call fails with
/// <see cref="ErrorCode.Paused"/>; pausing cancels <see cref="RunningToken"/>, which every
/// running query and script links to.
/// </summary>
public interface IPauseState
{
    bool IsPaused { get; }

    /// <summary>A token that is cancelled when the user pauses. A fresh one is issued on resume.</summary>
    CancellationToken RunningToken { get; }

    void Pause();

    void Resume();

    event EventHandler? Changed;
}
