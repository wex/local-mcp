namespace LocalMcp.Core.Contracts;

/// <summary>What the user is asked to approve (SPEC 7.2).</summary>
/// <param name="Client">Client label of the session.</param>
/// <param name="SessionId">MCP session the call belongs to.</param>
/// <param name="Tool">Tool that asks, e.g. <c>db_exec</c> or <c>run_js</c>.</param>
/// <param name="Profile">Profile the statement runs against.</param>
/// <param name="Statement">SQL text exactly as it will be sent (before placeholder rewriting).</param>
/// <param name="ParametersJson">Parameters as a JSON array.</param>
/// <param name="Origin">How the session reached the app; the prompt marks remote clients.</param>
/// <param name="Deadline">
/// When the prompt closes unanswered (and the request counts as denied by timeout), for the
/// prompt to show the time left. Null: the server's usual timeout, not shown.
/// </param>
/// <param name="RunsOnRetry">
/// True when the agent has been told the write is pending (<see cref="ErrorCode.ApprovalPending"/>)
/// and will repeat the call: allowing lets that one identical call run (PLAN 7e). The prompt
/// says so, because the statement does not run the moment the user allows it.
/// </param>
/// <param name="Kind">
/// What is approved (PLAN 7g). For <see cref="ApprovalKind.Http"/>, <paramref name="Profile"/> is
/// the API source, <paramref name="Statement"/> the method and full URL
/// (<c>POST https://api.example.com/v1/orders</c>, secrets redacted) and
/// <paramref name="ParametersJson"/> the body as JSON (form fields as an object; <c>null</c>
/// without a body). For <see cref="ApprovalKind.GraphQl"/>, <paramref name="Statement"/> is the
/// document and <paramref name="ParametersJson"/> the variables.
/// </param>
public sealed record ApprovalRequest(
    string Client,
    string SessionId,
    string Tool,
    string Profile,
    string Statement,
    string ParametersJson,
    ClientOrigin Origin = ClientOrigin.Pipe,
    DateTimeOffset? Deadline = null,
    bool RunsOnRetry = false,
    ApprovalKind Kind = ApprovalKind.Sql,
    bool OffersSessionApproval = false);

/// <summary>What an <see cref="ApprovalRequest"/> asks about.</summary>
public enum ApprovalKind
{
    /// <summary>A SQL statement against a profile.</summary>
    Sql,

    /// <summary>An HTTP request to an API source.</summary>
    Http,

    /// <summary>A GraphQL mutation to an API source.</summary>
    GraphQl,

    /// <summary>
    /// A Python run (PLAN 7h): <see cref="ApprovalRequest.Statement"/> is the whole source and
    /// <see cref="ApprovalRequest.ParametersJson"/> an object
    /// <c>{"packages": [...], "python": "3.14", "args": [...]}</c>; <see cref="ApprovalRequest.Profile"/>
    /// is empty. The prompt warns that the code runs without a sandbox as the user.
    /// </summary>
    Python,
}

public enum ApprovalDecision
{
    Allow,
    Deny,

    /// <summary>
    /// Allow, and let the same request run again without asking until the MCP session ends
    /// (PLAN 7h). Offered only when <see cref="ApprovalRequest.OffersSessionApproval"/>; for
    /// any other request it counts as <see cref="Allow"/>.
    /// </summary>
    AllowForSession,
}

/// <summary>
/// Shows an approval prompt and waits for the user (UI side: WP 1K). The server applies every
/// timeout by cancelling the token (two minutes for local clients; for a remote client's
/// pending write the prompt can outlive the tool call that opened it); the implementation
/// must then close the prompt and throw <see cref="OperationCanceledException"/>.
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
