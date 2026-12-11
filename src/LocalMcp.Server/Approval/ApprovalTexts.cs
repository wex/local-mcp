using System.Globalization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Approval;

/// <summary>
/// What the agent is told when a write was not allowed through, by what was asked about
/// (<see cref="ApprovalKind"/>): a SQL statement (<c>db_exec</c>, <c>conn.exec</c>), an HTTP
/// request (<c>api_request</c>, <c>api.request</c>) or a GraphQL mutation (<c>graphql</c>,
/// <c>api.graphql</c>). The SQL texts are those of Wave 7 word for word.
/// </summary>
internal static class ApprovalTexts
{
    /// <summary>What the user is asked about, for the agent: "statement", "request" or "mutation".</summary>
    public static string Noun(ApprovalKind kind) => kind switch
    {
        ApprovalKind.Http => "request",
        ApprovalKind.GraphQl => "mutation",
        ApprovalKind.Python => "Python script",
        _ => "statement",
    };

    /// <summary>The tool that waits for an approval across calls (wait, then retry).</summary>
    public static string RetryTool(ApprovalKind kind) => kind switch
    {
        ApprovalKind.Http => "api_request",
        ApprovalKind.GraphQl => "graphql",
        _ => "db_exec",
    };

    /// <summary>The arguments an identical retry repeats.</summary>
    public static string SameArguments(ApprovalKind kind) => kind switch
    {
        ApprovalKind.Http => "api, method, path, query, headers and body (or form)",
        ApprovalKind.GraphQl => "api, query, variables and operation_name",
        _ => "profile, sql and params",
    };

    public static string LocalTimeout(ApprovalKind kind, TimeSpan timeout) => string.Create(
        CultureInfo.InvariantCulture,
        $"The user did not answer the approval prompt within {timeout.TotalMinutes:0} minutes, so the {Noun(kind)} {NotDone(kind)}.");

    public static string Denied(ApprovalKind kind) => $"The user denied this {Noun(kind)}; it {NotDone(kind)}.";

    public static string NoTimeToAsk(ApprovalKind kind) =>
        $"There was no time left in this call to ask the user (the remote client's time limit), so the {Noun(kind)} {NotDone(kind)}. {ScriptCannotWait(kind)}";

    public static string ShortWindow(ApprovalKind kind, TimeSpan window) => string.Create(
        CultureInfo.InvariantCulture,
        $"The user did not answer the approval prompt within {Math.Ceiling(window.TotalSeconds):0} seconds (they may not be at their computer), so the prompt closed and the {Noun(kind)} {NotDone(kind)}. {ScriptCannotWait(kind)}");

    public static string PendingDenied(ApprovalKind kind) =>
        $"The user denied this {Noun(kind)} in the local-mcp app; it {NotDone(kind)}. Do not repeat it unless the user asks you to.";

    public static string Expired(ApprovalKind kind, TimeSpan lifetime) => string.Create(
        CultureInfo.InvariantCulture,
        $"The user did not answer the approval prompt within {lifetime.TotalMinutes:0} minutes, so the prompt closed and the {Noun(kind)} {NotDone(kind)}. Calling {RetryTool(kind)} again asks the user again.");

    public static string Withdrawn(ApprovalKind kind) =>
        $"The approval prompt for this {Noun(kind)} was withdrawn because the user changed this client's access in the local-mcp app (writes or remote access turned off, or the client's access revoked); the {Noun(kind)} {NotDone(kind)}.";

    /// <summary>The <see cref="ErrorCode.ApprovalPending"/> text: what the agent must do next.</summary>
    public static string Pending(ApprovalKind kind, int minutes) => string.Create(
        CultureInfo.InvariantCulture,
        $"This write needs the user's approval in the local-mcp app on their computer, and they have not answered yet; {(kind == ApprovalKind.Sql ? "it has not run" : "it has not been sent")}. Ask the user to approve it there, then call {RetryTool(kind)} again with exactly the same {SameArguments(kind)} within {minutes} minute{(minutes == 1 ? string.Empty : "s")}. Only that identical call runs, once; any other call asks the user again.");

    private static string NotDone(ApprovalKind kind) => kind is ApprovalKind.Sql or ApprovalKind.Python ? "was not run" : "was not sent";

    private static string ScriptCannotWait(ApprovalKind kind) => kind switch
    {
        ApprovalKind.Http => "A write from a script cannot wait for the user to answer and be retried; for a single request, use api_request, which waits for the approval across calls.",
        ApprovalKind.GraphQl => "A write from a script cannot wait for the user to answer and be retried; for a single mutation, use the graphql tool, which waits for the approval across calls.",
        _ => "A write from a script cannot wait for the user to answer and be retried; for a single change, use db_exec, which waits for the approval across calls.",
    };
}
