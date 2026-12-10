using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Apis;

[McpServerToolType]
internal static class GraphQlTool
{
    public const string Name = "graphql";

    // A mutation changes data (subject to the API's write mode), so the tool is not read-only.
    [McpServerTool(Name = Name, Title = "Run a GraphQL query or mutation", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Sends a GraphQL document to a GraphQL API from list_apis, with 'variables' (an object) and, when the
        document has several operations, 'operation_name'. Pass values in variables rather than writing them into
        the document. A query reads and runs directly. A mutation changes data and follows the API's write mode
        exactly as db_exec does: 'never' fails with WRITE_NOT_ALLOWED, 'ask' shows the document and variables to
        the user and waits up to two minutes for approval, 'allow' sends it. For a remote (cloud) client every
        mutation asks and the call waits only about 20 seconds; unanswered, it fails with APPROVAL_PENDING: ask the
        user to approve it in the local-mcp app and call graphql again with exactly the same api, query, variables
        and operation_name. Subscriptions are not supported (USAGE). Use api_describe to see the schema first.
        Returns status, headers, content_type, the response as 'json' (with GraphQL 'data' and 'errors': errors are
        data, not a failed call), truncated, bytes and elapsed_ms.
        """)]
    public static Task<CallToolResult> Run(
        ToolExecutor executor,
        ClientSession session,
        ApiAccess apis,
        ClientPolicies policies,
        TimeProvider time,
        McpServer server,
        [Description("API name from list_apis (a graphql API).")] string api,
        [Description("The GraphQL document: a query or a mutation.")] string query,
        [Description("Values of the document's variables, as an object.")] JsonElement? variables = null,
        [Description("Which operation to run when the document has several.")] string? operation_name = null,
        [Description("Cap on the response body in bytes. Can only lower the API's limit.")] long? max_bytes = null,
        [Description("Timeout in seconds. Can only lower the API's limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Profile = api,
            Statement = query,
            ParametersJson = ApiArguments.CompactJson(variables),
            ArgumentsJson = ToolArguments.ArgumentsJson(("operation_name", operation_name), ("max_bytes", max_bytes), ("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                // The executor's time cap started just before this body.
                var startedAt = time.GetUtcNow();
                var policy = policies.For(session);
                var limits = ToolArguments.Limits(maxBytes: max_bytes, timeoutSeconds: timeout_seconds);
                var request = new GraphQlRequest(ToolArguments.Required(query, nameof(query)))
                {
                    Variables = ApiArguments.Variables(variables),
                    OperationName = ToolArguments.Optional(operation_name),
                };

                var source = await apis.ResolveAsync(policy, api, ct).ConfigureAwait(false);
                call.Profile = source.Name;
                var remoteWait = policy.IsRemote
                    ? RemoteWriteWait.ForRetry(session.PrincipalId ?? Guid.Empty, RemoteWriteWait.EndOf(startedAt, policy.CallTimeout))
                    : null;
                var (response, authorization) = await apis.GraphQlAsync(
                    new ApiGraphQl(session, policy, source, request, Name, limits, PreApproval: null, remoteWait),
                    ct).ConfigureAwait(false);
                if (policy.IsRemote && authorization is { } given)
                {
                    call.Note = RemoteApprovalNotes.For(given);
                }

                call.HttpStatus = response.Status;
                return ApiResponseOutput.From(response, ApiAccess.Options(policy, source, limits).Limits.MaxBytes);
            },
            cancellationToken);
    }
}
