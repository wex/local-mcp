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
internal static class ApiRequestTool
{
    public const string Name = "api_request";

    [McpServerTool(Name = Name, Title = "Send a writing request to an HTTP API", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Sends a request that changes data (POST, PUT, PATCH or DELETE) to a REST API from list_apis, on a path
        relative to the API's base URL, with a JSON 'body' or form fields in 'form'. What happens depends on the
        API's write mode from list_apis, exactly as for db_exec: 'never' fails with WRITE_NOT_ALLOWED, 'ask' shows the
        method, full URL and body to the user and waits up to two minutes for Allow or Deny (APPROVAL_DENIED,
        APPROVAL_TIMEOUT), 'allow' sends it directly. For a remote (cloud) client every write asks, and the call waits
        only about 20 seconds: if the user has not answered by then it fails with APPROVAL_PENDING and the prompt
        stays open for 10 minutes. Then ask the user to approve it in the local-mcp app and call api_request again
        with exactly the same api, method, path, query, headers and body (or form); the approval lets that one
        identical call run once. Use api_get for reads. Returns status, headers, content_type, the body as 'json' or
        'text', truncated, bytes and elapsed_ms; a non-2xx status is a result, not an error.
        """)]
    public static Task<CallToolResult> Request(
        ToolExecutor executor,
        ClientSession session,
        ApiAccess apis,
        ClientPolicies policies,
        TimeProvider time,
        McpServer server,
        [Description("API name from list_apis.")] string api,
        [Description("POST, PUT, PATCH or DELETE.")] string method,
        [Description("Path relative to the API's base URL, for example v1/orders/42. Never a full URL.")] string path,
        [Description("Query parameters as an object. An array value repeats the parameter.")] JsonElement? query = null,
        [Description("Request headers as an object; only those list_apis shows in request_headers.")] JsonElement? headers = null,
        [Description("The JSON body to send.")] JsonElement? body = null,
        [Description("Form fields to send as application/x-www-form-urlencoded, as an object; instead of 'body'.")] JsonElement? form = null,
        [Description("Cap on the response body in bytes. Can only lower the API's limit.")] long? max_bytes = null,
        [Description("Timeout in seconds. Can only lower the API's limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var verb = method?.Trim().ToUpperInvariant() ?? string.Empty;
        string? bodyJson = null;
        ApiBody? requestBody = null;
        LocalMcpException? badBody = null;
        try
        {
            requestBody = ApiArguments.Body(body, form);
            bodyJson = ApiArguments.LogBody(requestBody);
        }
        catch (LocalMcpException ex)
        {
            badBody = ex;
        }

        var call = new ToolCall(session, Name)
        {
            Profile = api,
            Statement = $"{verb} {path}",
            ParametersJson = bodyJson,
            ArgumentsJson = ApiArguments.LogArguments(("query", query), ("headers", headers), ("max_bytes", max_bytes), ("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                // The executor's time cap started just before this body.
                var startedAt = time.GetUtcNow();
                if (badBody is not null)
                {
                    throw badBody;
                }

                var policy = policies.For(session);
                var limits = ToolArguments.Limits(maxBytes: max_bytes, timeoutSeconds: timeout_seconds);
                var request = new ApiRequest(ToolArguments.Required(method, nameof(method)), ToolArguments.Required(path, nameof(path)))
                {
                    Query = ApiArguments.Query(query),
                    Headers = ApiArguments.Headers(headers),
                    Body = requestBody,
                };

                // A remote client needs writes in its policy (the executor refuses the tool
                // otherwise), and an API outside it fails as a missing one, before anyone is asked.
                policy.CheckApiWrites();
                var source = await apis.ResolveAsync(policy, api, ct).ConfigureAwait(false);
                call.Profile = source.Name;
                if (source.Kind == ApiKind.Rest && verb is "POST" or "PUT" or "PATCH" or "DELETE")
                {
                    call.Statement = $"{verb} {apis.Client.DisplayUrl(source, request with { Method = verb })}";
                }

                // A remote client's write waits for the user within its time cap, then is pending
                // for an identical retry (PLAN 7e, 7g).
                var remoteWait = policy.IsRemote
                    ? RemoteWriteWait.ForRetry(session.PrincipalId ?? Guid.Empty, RemoteWriteWait.EndOf(startedAt, policy.CallTimeout))
                    : null;
                var (response, authorization) = await apis.WriteAsync(
                    new ApiWrite(session, policy, source, request, Name, limits, PreApproval: null, remoteWait),
                    ct).ConfigureAwait(false);
                if (policy.IsRemote)
                {
                    call.Note = RemoteApprovalNotes.For(authorization);
                }

                call.HttpStatus = response.Status;
                return ApiResponseOutput.From(response, ApiAccess.Options(policy, source, limits).Limits.MaxBytes);
            },
            cancellationToken);
    }
}
