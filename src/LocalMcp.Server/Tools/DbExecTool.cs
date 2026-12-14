using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

[McpServerToolType]
internal static class DbExecTool
{
    public const string Name = "db_exec";

    [McpServerTool(Name = Name, Title = "Run a writing SQL statement", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Runs one SQL statement that changes data or schema (INSERT, UPDATE, DELETE, CREATE, ...) against a profile
        and commits it. What happens depends on the profile's write mode from list_profiles: 'never' fails with
        WRITE_NOT_ALLOWED, 'ask' shows the statement and parameters to the user and waits up to two minutes for
        Allow or Deny (APPROVAL_DENIED, APPROVAL_TIMEOUT), 'allow' runs it directly. For a remote (cloud) client
        every write asks, and the call waits only about 20 seconds: if the user has not answered by then it fails
        with APPROVAL_PENDING and the prompt stays open for 10 minutes. Then ask the user to approve it in the
        local-mcp app and call db_exec again with exactly the same profile, sql and params; the approval lets that
        one identical call run once. Pass values in 'params' and write ? where each goes (?? for a literal question
        mark); never paste values into the SQL. One statement per call. Use db_query for reading. Returns
        rows_affected and elapsed_ms.
        """)]
    public static Task<CallToolResult> Exec(
        ToolExecutor executor,
        WriteGate gate,
        ClientSession session,
        IQueryRunner runner,
        ClientPolicies policies,
        ApiAccess apis,
        TimeProvider time,
        McpServer server,
        [Description("Profile name from list_profiles.")] string profile,
        [Description("One SQL statement in the profile's dialect, with ? placeholders for values.")] string sql,
        [Description("Values for the ? placeholders, in order. Each is a string, number, boolean or null.")] JsonElement[]? @params = null,
        [Description("Statement timeout in seconds. Can only lower the profile's limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var parametersJson = ToolArguments.ParametersJson(@params);
        var call = new ToolCall(session, Name)
        {
            Profile = profile,
            Statement = sql,
            ParametersJson = parametersJson,
            ArgumentsJson = ToolArguments.ArgumentsJson(("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            ct => apis.HintApiAsync(policies.For(session), profile, async () =>
            {
                // The executor's time cap started just before this body.
                var startedAt = time.GetUtcNow();
                var request = new StatementRequest(
                    ToolArguments.Required(profile, nameof(profile)),
                    ToolArguments.Required(sql, nameof(sql)),
                    ToolArguments.ConvertParameters(@params),
                    ToolArguments.Limits(timeoutSeconds: timeout_seconds));

                // A remote client needs writes in its policy (the executor already refused the
                // call otherwise), and a profile outside it fails as the gate fails a missing one,
                // before anyone is asked.
                var policy = policies.For(session);
                policy.CheckWrites();
                policy.CheckProfileAsGate(request.Profile);

                // A remote client's write waits for the user within its time cap, then is pending
                // for an identical retry (PLAN 7e).
                var remoteWait = policy.IsRemote
                    ? RemoteWriteWait.ForRetry(session.PrincipalId ?? Guid.Empty, RemoteWriteWait.EndOf(startedAt, policy.CallTimeout))
                    : null;
                var authorization = await gate.AuthorizeAsync(
                    new ApprovalRequest(session.DisplayName, session.SessionId, Name, request.Profile, request.Sql, parametersJson ?? "[]", session.Origin),
                    preApproval: null,
                    remoteWait,
                    ct).ConfigureAwait(false);
                if (policy.IsRemote)
                {
                    call.Note = RemoteApprovalNotes.For(authorization);
                }

                var result = await policies.Queries(session, runner).ExecAsync(request, ct).ConfigureAwait(false);
                call.RowCount = result.RowsAffected;
                return new ExecOutput(result.RowsAffected, result.ElapsedMs);
            }, ct),
            cancellationToken);
    }

    internal sealed record ExecOutput(long RowsAffected, long ElapsedMs);
}
