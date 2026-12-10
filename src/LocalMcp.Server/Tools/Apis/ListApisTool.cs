using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Apis;

[McpServerToolType]
internal static class ListApisTool
{
    public const string Name = "list_apis";

    [McpServerTool(Name = Name, Title = "List HTTP and GraphQL APIs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the HTTP (REST) and GraphQL APIs the user has set up as data sources. For each API you get its name
        (pass it as 'api' to api_describe, api_get, api_request, graphql and workspace_load), its kind (rest or
        graphql), the user's description of what it holds, its base URL (REST: every path is relative to it; GraphQL:
        the endpoint), allowed_paths (REST: path prefixes you may use; empty means every path under the base),
        read_post_paths (REST: POST paths that only read, which api_get may send), request_headers (the headers you
        may set), its write mode (never: api_request and GraphQL mutations are refused; ask: each one waits for the
        user's approval; allow: they run directly), the ceilings of a response (max_bytes, timeout_seconds), which
        tool arguments can lower but not raise, requests_per_minute, and description_available: whether
        api_describe can summarise the API's operations. Authentication is added by local-mcp; you never see or send it.
        """)]
    public static Task<CallToolResult> ListApis(
        ToolExecutor executor,
        ClientSession session,
        ApiAccess apis,
        ClientPolicies policies,
        McpServer server,
        CancellationToken cancellationToken) =>
        executor.RunAsync(
            new ToolCall(session, Name),
            server,
            async ct =>
            {
                // A remote client sees only the APIs its policy allows, with the write mode and
                // limits it actually gets.
                var policy = policies.For(session);
                var visible = await apis.VisibleAsync(policy, ct).ConfigureAwait(false);
                return new ApiList(visible.Select(s => ApiSummary.From(s, policy)).ToList());
            },
            cancellationToken);

    internal sealed record ApiList(IReadOnlyList<ApiSummary> Apis);

    /// <summary>
    /// What an agent may know about an API source (PLAN 7g): never its authentication, secret,
    /// default headers or token URL. Built field by field so a new <see cref="ApiSource"/> property
    /// can never leak by default.
    /// </summary>
    internal sealed record ApiSummary(
        string Name,
        string Kind,
        string Description,
        string BaseUrl,
        IReadOnlyList<string> AllowedPaths,
        IReadOnlyList<string> ReadPostPaths,
        IReadOnlyList<string> RequestHeaders,
        string WriteMode,
        ApiLimitsOutput Limits,
        int RequestsPerMinute,
        bool DescriptionAvailable)
    {
        public static ApiSummary From(ApiSource source, SessionPolicy policy)
        {
            var limits = policy.Cap(source.ResponseCeiling);
            var rest = source.Kind == ApiKind.Rest;
            return new ApiSummary(
                source.Name,
                KindName(source.Kind),
                source.Description,
                source.BaseUrl,
                rest ? [.. source.AllowedPaths] : [],
                rest ? [.. source.ReadPostPaths] : [],
                [.. ApiArguments.SafeRequestHeaders, .. source.AllowedRequestHeaders.Where(h => !ApiArguments.SafeRequestHeaders.Contains(h, StringComparer.OrdinalIgnoreCase))],
                ListProfilesTool.ProfileSummary.WriteModeName(policy.EffectiveWriteMode(source.WriteMode)),
                new ApiLimitsOutput(limits.MaxBytes, (long)Math.Ceiling(limits.Timeout.TotalSeconds)),
                source.RequestsPerMinute,
                !rest || !string.IsNullOrWhiteSpace(source.OpenApiUrl));
        }

        public static string KindName(ApiKind kind) => kind == ApiKind.GraphQl ? "graphql" : "rest";
    }

    internal sealed record ApiLimitsOutput(long MaxBytes, long TimeoutSeconds);
}
