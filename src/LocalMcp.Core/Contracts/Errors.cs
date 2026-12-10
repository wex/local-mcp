namespace LocalMcp.Core.Contracts;

/// <summary>Error codes of SPEC 6. The wire form is SCREAMING_SNAKE_CASE (<see cref="ErrorCodes.ToWire"/>).</summary>
public enum ErrorCode
{
    /// <summary>Bad arguments, multiple statements, unknown table.</summary>
    Usage,

    /// <summary>No such profile, or it is not enabled for agents.</summary>
    UnknownProfile,

    /// <summary>The database rejected the statement.</summary>
    QueryError,

    /// <summary>A write was attempted through a read-only tool.</summary>
    ReadOnlyViolation,

    /// <summary>The profile's write mode is <see cref="WriteMode.Never"/>.</summary>
    WriteNotAllowed,

    /// <summary>The user refused.</summary>
    ApprovalDenied,

    /// <summary>The user did not answer in time.</summary>
    ApprovalTimeout,

    /// <summary>A workspace or export limit was reached.</summary>
    LimitExceeded,

    /// <summary>Cannot connect or authenticate.</summary>
    ConnectionFailed,

    Timeout,

    Cancelled,

    /// <summary>Uncaught exception in a script.</summary>
    ScriptError,

    /// <summary>The user has paused the server.</summary>
    Paused,

    /// <summary>A bug in local-mcp itself. Message is generic; details go to the app log only.</summary>
    Internal,

    /// <summary>
    /// The client's policy does not allow this (a remote client writing, or reading a shared
    /// folder without permission; decision 0001, 4.6). Profiles outside the policy are
    /// <see cref="UnknownProfile"/> instead, so their existence is not revealed.
    /// </summary>
    NotAllowedForClient,

    /// <summary>
    /// A remote client's write waits for the user, who has not answered yet (PLAN 7e). The
    /// prompt stays open; the agent should ask the user and then repeat exactly the same
    /// call, which runs once the user has allowed it.
    /// </summary>
    ApprovalPending,

    /// <summary>No such API source, or it is not enabled for agents (or not allowed for a remote client), like <see cref="UnknownProfile"/> (PLAN 7g).</summary>
    UnknownApi,

    /// <summary>An API refused or broke a request that the app made for a load or a description (an error status, or a body that is not what was expected). A plain call returns the status as data instead.</summary>
    ApiError,
}

public static class ErrorCodes
{
    public static string ToWire(this ErrorCode code) => code switch
    {
        ErrorCode.Usage => "USAGE",
        ErrorCode.UnknownProfile => "UNKNOWN_PROFILE",
        ErrorCode.QueryError => "QUERY_ERROR",
        ErrorCode.ReadOnlyViolation => "READ_ONLY_VIOLATION",
        ErrorCode.WriteNotAllowed => "WRITE_NOT_ALLOWED",
        ErrorCode.ApprovalDenied => "APPROVAL_DENIED",
        ErrorCode.ApprovalTimeout => "APPROVAL_TIMEOUT",
        ErrorCode.LimitExceeded => "LIMIT_EXCEEDED",
        ErrorCode.ConnectionFailed => "CONNECTION_FAILED",
        ErrorCode.Timeout => "TIMEOUT",
        ErrorCode.Cancelled => "CANCELLED",
        ErrorCode.ScriptError => "SCRIPT_ERROR",
        ErrorCode.Paused => "PAUSED",
        ErrorCode.Internal => "INTERNAL",
        ErrorCode.NotAllowedForClient => "NOT_ALLOWED_FOR_CLIENT",
        ErrorCode.ApprovalPending => "APPROVAL_PENDING",
        ErrorCode.UnknownApi => "UNKNOWN_API",
        ErrorCode.ApiError => "API_ERROR",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };
}

/// <summary>
/// The one exception type that crosses component boundaries. Everything below the MCP
/// layer throws this (or lets <see cref="OperationCanceledException"/> through); the
/// server turns it into an MCP tool error.
/// </summary>
/// <remarks>
/// <see cref="Exception.Message"/> is shown to the agent and written to the activity log,
/// so it must already be free of passwords and connection strings. Drivers are
/// responsible for that when they translate their own exceptions.
/// </remarks>
public sealed class LocalMcpException : Exception
{
    public LocalMcpException(ErrorCode code, string message)
        : base(message)
    {
        Code = code;
    }

    public LocalMcpException(ErrorCode code, string message, Exception? innerException)
        : base(message, innerException)
    {
        Code = code;
    }

    public ErrorCode Code { get; }

    /// <summary>
    /// Optional structured context returned to the agent next to the code and message, e.g.
    /// the captured <c>console</c> of a failed script. Same rules as the message: already
    /// redacted, never a password or connection string.
    /// </summary>
    public System.Text.Json.Nodes.JsonObject? Details { get; init; }

    public override string ToString() => $"{Code.ToWire()}: {Message}";
}
