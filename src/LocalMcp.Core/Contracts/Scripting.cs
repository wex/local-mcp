using System.Text.Json.Nodes;

namespace LocalMcp.Core.Contracts;

/// <summary>Limits for one script run (SPEC 9.1).</summary>
public sealed record ScriptLimits
{
    public static ScriptLimits Default { get; } = new();

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Live memory the script may use: the worker's managed heap limit and, plus runtime
    /// overhead, the hard cap of its job object. Reaching it fails with
    /// <see cref="ErrorCode.LimitExceeded"/>.
    /// </summary>
    public long MaxMemoryBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>
    /// Jint's memory constraint. It counts every byte the script's thread allocates during the
    /// run, garbage included, so it caps total work rather than live memory and is set much
    /// higher than <see cref="MaxMemoryBytes"/>. Checked between statements.
    /// </summary>
    public long MaxAllocatedBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    public int MaxRecursionDepth { get; init; } = 256;

    public long MaxStatements { get; init; } = 50_000_000;

    /// <summary>Captured <c>console.log</c> output beyond this is cut and marked truncated.</summary>
    public int MaxConsoleBytes { get; init; } = 16 * 1024;

    /// <summary>The serialised <c>output(...)</c> value beyond this fails with <see cref="ErrorCode.LimitExceeded"/>.</summary>
    public int MaxOutputBytes { get; init; } = 32 * 1024;
}

/// <summary>A script to run: source text, the <c>args</c> array, and limits.</summary>
public sealed record ScriptRequest(string Source, IReadOnlyList<JsonNode?> Args, ScriptLimits Limits);

/// <summary>
/// Result of a script. <see cref="Output"/> is the value passed to <c>output(...)</c> (null if
/// it was never called); <see cref="Console"/> is the captured <c>console.log</c> text.
/// </summary>
public sealed record ScriptResult(JsonNode? Output, string Console, bool ConsoleTruncated, long ElapsedMs);

/// <summary>
/// What a script may do outside itself (SPEC 9.1 host API), implemented app-side (WP 2G) with
/// the same guardrails as the tools: profile lookup, read-only queries, the write gate and
/// approval for <see cref="ExecAsync"/>, the session's workspace, API sources (PLAN 7g, the
/// <c>api.*</c> members, with default bodies for hosts that have none), and the activity log.
/// Errors are <see cref="LocalMcpException"/>; the engine turns them into JavaScript errors
/// whose <c>code</c> property is the wire code, which a script may catch.
/// </summary>
public interface IScriptHost
{
    /// <summary>
    /// Checks a profile when a script calls <c>open(profile)</c>, so a wrong name fails at that
    /// line. Returns the profile's canonical name; a missing profile, or one not enabled for
    /// agents, throws <see cref="ErrorCode.UnknownProfile"/>.
    /// </summary>
    Task<string> OpenAsync(string profile, CancellationToken cancellationToken);

    Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken);

    Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken);

    Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken);

    Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken);

    Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken);

    /// <summary>
    /// <c>api.get(api, path, options)</c> (PLAN 7g): a read from a REST API source (GET, HEAD, or a
    /// POST on one of its read POST paths), with the checks of the <c>api_get</c> tool. A missing,
    /// disabled or hidden API throws <see cref="ErrorCode.UnknownApi"/>. A non-2xx status is a
    /// response, not an error. Hosts without API sources throw <see cref="ErrorCode.Usage"/>.
    /// </summary>
    Task<ApiResponse> ApiGetAsync(string api, ApiRequest request, CancellationToken cancellationToken) =>
        throw new LocalMcpException(ErrorCode.Usage, ApiCallsNotAvailable);

    /// <summary>
    /// <c>api.request(api, method, path, options)</c>: a write (POST, PUT, PATCH, DELETE) to a REST
    /// API source, subject to its write mode and approval like the <c>api_request</c> tool.
    /// </summary>
    Task<ApiResponse> ApiRequestAsync(string api, ApiRequest request, CancellationToken cancellationToken) =>
        throw new LocalMcpException(ErrorCode.Usage, ApiCallsNotAvailable);

    /// <summary>
    /// <c>api.graphql(api, query, variables, operationName)</c>: a GraphQL query, or a mutation
    /// subject to the source's write mode and approval like the <c>graphql</c> tool.
    /// </summary>
    Task<ApiResponse> ApiGraphQlAsync(string api, GraphQlRequest request, CancellationToken cancellationToken) =>
        throw new LocalMcpException(ErrorCode.Usage, ApiCallsNotAvailable);

    /// <summary>
    /// <c>localmcp.workspace.import_file(table, name)</c> (PLAN 7h): imports a file a Python
    /// script wrote in its own run folder into a workspace table, like <c>workspace_import</c>
    /// (unknown origin). <paramref name="fullPath"/> was checked by the bridge to lie in that
    /// folder.
    /// </summary>
    Task<WorkspaceTableInfo> ImportRunFileAsync(string table, string fullPath, FileFormat format, bool replace, ImportOptions options, CancellationToken cancellationToken) =>
        throw new LocalMcpException(ErrorCode.Usage, "Importing a run's files is not available here.");

    /// <summary>
    /// The time this host's calls have spent waiting for the user's answer to an approval
    /// prompt, including a wait in progress (PLAN 7i). A Python run's time cap leaves it out.
    /// </summary>
    TimeSpan ApprovalWait => TimeSpan.Zero;

    /// <summary>What a host without API sources says to <c>api.*</c>.</summary>
    public const string ApiCallsNotAvailable = "API calls (api.get, api.request, api.graphql) are not available here.";
}

/// <summary>
/// Runs a script (WP 2F: in a worker process, using WP 2E's engine). Failure modes:
/// <list type="bullet">
/// <item>Uncaught exception in the script, or a syntax error: <see cref="ErrorCode.ScriptError"/>
/// with the message and line/column. An uncaught host error keeps its code in the message
/// (e.g. "APPROVAL_DENIED: ...").</item>
/// <item><see cref="ScriptLimits.Timeout"/>: <see cref="ErrorCode.Timeout"/>.</item>
/// <item>Memory, recursion, statement or output limit: <see cref="ErrorCode.LimitExceeded"/>.</item>
/// <item>The worker crashing or failing to start: <see cref="ErrorCode.Internal"/>.</item>
/// <item>Cancellation: <see cref="OperationCanceledException"/>; the worker is killed.</item>
/// </list>
/// </summary>
public interface IScriptRunner
{
    Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken);
}
