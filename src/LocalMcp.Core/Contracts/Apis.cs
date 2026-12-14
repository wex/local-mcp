using System.Text.Json.Nodes;

namespace LocalMcp.Core.Contracts;

/// <summary>What kind of API an <see cref="ApiSource"/> is (PLAN 7g).</summary>
public enum ApiKind
{
    /// <summary>An HTTP API addressed by paths under <see cref="ApiSource.BaseUrl"/>.</summary>
    Rest,

    /// <summary>A GraphQL endpoint at <see cref="ApiSource.BaseUrl"/>: queries read, mutations write, subscriptions are refused.</summary>
    GraphQl,
}

/// <summary>How the app authenticates to an API. The secret, when the kind has one, is in <see cref="ISecretStore"/>.</summary>
public enum ApiAuthKind
{
    None,

    /// <summary>A key in a request header named <see cref="ApiAuth.Name"/> (for example <c>X-Api-Key</c>).</summary>
    ApiKeyHeader,

    /// <summary>A key in a query parameter named <see cref="ApiAuth.Name"/>. The activity log and messages never show its value.</summary>
    ApiKeyQuery,

    /// <summary><c>Authorization: Bearer &lt;secret&gt;</c>.</summary>
    Bearer,

    /// <summary><c>Authorization: Basic</c> with <see cref="ApiAuth.UserName"/> and the secret as the password.</summary>
    Basic,

    /// <summary>
    /// OAuth 2 client credentials: the app gets an access token from <see cref="ApiAuth.TokenUrl"/>
    /// with <see cref="ApiAuth.UserName"/> as the client id and the secret as the client secret,
    /// keeps it in memory until shortly before it expires, and never stores it.
    /// </summary>
    ClientCredentials,
}

/// <summary>
/// Authentication settings of an <see cref="ApiSource"/>, without the secret. The secret (API
/// key, bearer token, basic password or client secret) is stored in <see cref="ISecretStore"/>
/// under the source's <see cref="ApiSource.Id"/> as <see cref="SecretKind.Password"/>; ids
/// never collide with profile ids, so the store needs no separate kind.
/// </summary>
public sealed record ApiAuth
{
    public ApiAuthKind Kind { get; init; } = ApiAuthKind.None;

    /// <summary>The header name (<see cref="ApiAuthKind.ApiKeyHeader"/>) or query parameter name (<see cref="ApiAuthKind.ApiKeyQuery"/>).</summary>
    public string? Name { get; init; }

    /// <summary>The user name (<see cref="ApiAuthKind.Basic"/>) or client id (<see cref="ApiAuthKind.ClientCredentials"/>).</summary>
    public string? UserName { get; init; }

    /// <summary>Client credentials: the token endpoint, an absolute <c>https</c> URL (<c>http</c> only to a loopback address).</summary>
    public string? TokenUrl { get; init; }

    /// <summary>Client credentials: the <c>scope</c> to ask for, or null.</summary>
    public string? Scope { get; init; }

    /// <summary>Client credentials: the <c>audience</c> to ask for (some providers need it), or null.</summary>
    public string? Audience { get; init; }
}

/// <summary>
/// Ceilings for an API response that goes to the model's context. Like
/// <see cref="QueryLimits"/>, a call may only lower them.
/// </summary>
public sealed record ApiLimits(long MaxBytes, TimeSpan Timeout)
{
    public static ApiLimits Default { get; } = new(32 * 1024, TimeSpan.FromSeconds(30));

    /// <summary>These limits lowered to what <paramref name="requested"/> asks for (rows are ignored).</summary>
    public ApiLimits LowerTo(RequestedLimits? requested)
    {
        if (requested is null)
        {
            return this;
        }

        return new ApiLimits(
            requested.MaxBytes is > 0 and var b && b < MaxBytes ? b : MaxBytes,
            requested.Timeout is { } t && t > TimeSpan.Zero && t < Timeout ? t : Timeout);
    }
}

/// <summary>
/// An HTTP or GraphQL API the user set up in the app (PLAN 7g), next to database profiles.
/// Created and edited only by the user; agents see <see cref="Name"/>, <see cref="Description"/>,
/// <see cref="Kind"/>, <see cref="BaseUrl"/>, <see cref="AllowedPaths"/>, <see cref="WriteMode"/>
/// and the limits, never the authentication details.
/// </summary>
public sealed record ApiSource
{
    /// <summary>Stable identity; the secret is keyed by it.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Unique among API sources and profiles, case-insensitive; same rules as profile names.</summary>
    public required string Name { get; init; }

    /// <summary>Free text written by the user; shown to agents by <c>list_apis</c>.</summary>
    public string Description { get; init; } = string.Empty;

    public required ApiKind Kind { get; init; }

    /// <summary>
    /// REST: the base every path is relative to. GraphQL: the endpoint. An absolute <c>https</c>
    /// URL (<c>http</c> only to a loopback address) without user info, query or fragment.
    /// </summary>
    public required string BaseUrl { get; init; }

    public ApiAuth Auth { get; init; } = new();

    /// <summary>REST: path prefixes under the base an agent may use (<c>/v1/customers</c>); empty allows every path under the base.</summary>
    public IReadOnlyList<string> AllowedPaths { get; init; } = [];

    /// <summary>REST: POST paths (prefixes, like <see cref="AllowedPaths"/>) that only read, for APIs that search with POST. Everything else but GET and HEAD writes.</summary>
    public IReadOnlyList<string> ReadPostPaths { get; init; } = [];

    /// <summary>Headers sent with every request (not secrets; for example <c>Accept-Version</c>). Never authentication headers.</summary>
    public IReadOnlyDictionary<string, string> DefaultHeaders { get; init; } = new Dictionary<string, string>();

    /// <summary>Extra request header names an agent may set, beyond the built-in safe set (<c>Accept</c>, <c>Accept-Language</c>, <c>If-None-Match</c>).</summary>
    public IReadOnlyList<string> AllowedRequestHeaders { get; init; } = [];

    /// <summary>REST: where the OpenAPI document is, a path under the base or an absolute URL on the same host; null when there is none.</summary>
    public string? OpenApiUrl { get; init; }

    /// <summary>Writes: non-GET REST requests (except <see cref="ReadPostPaths"/>) and GraphQL mutations.</summary>
    public WriteMode WriteMode { get; init; } = WriteMode.Never;

    public ApiLimits ResponseCeiling { get; init; } = ApiLimits.Default;

    public LoadLimits LoadCeiling { get; init; } = LoadLimits.Default;

    /// <summary>Requests per minute to this API, from all sessions together. 1-6000.</summary>
    public int RequestsPerMinute { get; init; } = 60;

    /// <summary>When false, the API is invisible to agents and tools fail with <see cref="ErrorCode.UnknownApi"/>.</summary>
    public bool EnabledForAgents { get; init; } = true;
}

/// <summary>
/// Persistent API source storage (<c>api-sources.json</c> under <c>AppPaths.SettingsDirectory</c>),
/// with the profile store's rules: only the app's UI writes, and a file that cannot be used is
/// never overwritten (every member throws <see cref="LocalMcpException"/> with
/// <see cref="ErrorCode.Internal"/> naming the file and the reason).
/// </summary>
public interface IApiSourceStore
{
    Task<IReadOnlyList<ApiSource>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds an API source by name, case-insensitively. Disabled ones are returned too.</summary>
    Task<ApiSource?> FindAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or updates by <see cref="ApiSource.Id"/>. Throws <see cref="LocalMcpException"/>
    /// with <see cref="ErrorCode.Usage"/> on an invalid source, or a name taken by another API
    /// source or by a profile.
    /// </summary>
    Task SaveAsync(ApiSource source, CancellationToken cancellationToken = default);

    /// <summary>Removes the source. Does not touch the secret; callers remove it separately.</summary>
    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);

    event EventHandler? Changed;
}

/// <summary>Whether a request reads or writes (PLAN 7g).</summary>
public enum ApiOperation
{
    Read,
    Write,
}

/// <summary>A request body: JSON text, or form fields sent as <c>application/x-www-form-urlencoded</c>.</summary>
public sealed record ApiBody
{
    /// <summary>A JSON body (sent as <c>application/json</c>).</summary>
    public JsonNode? Json { get; init; }

    /// <summary>Form fields; used when <see cref="Json"/> is null.</summary>
    public IReadOnlyList<KeyValuePair<string, string>>? Form { get; init; }
}

/// <summary>
/// One REST request, as an agent states it: never a URL, only a path relative to
/// <see cref="ApiSource.BaseUrl"/>, which the client joins, normalises and checks.
/// </summary>
/// <param name="Method">GET, HEAD, POST, PUT, PATCH or DELETE.</param>
/// <param name="Path">Relative to the base, for example <c>v1/customers</c> or <c>/v1/customers/42</c>.</param>
public sealed record ApiRequest(string Method, string Path)
{
    public IReadOnlyList<KeyValuePair<string, string>> Query { get; init; } = [];

    /// <summary>Headers the agent asks for; only the allowed names pass, the rest is refused with <see cref="ErrorCode.Usage"/>.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public ApiBody? Body { get; init; }
}

/// <summary>A GraphQL request. Which operation runs, and whether it writes, is decided by parsing <see cref="Query"/>.</summary>
public sealed record GraphQlRequest(string Query)
{
    public JsonObject? Variables { get; init; }

    /// <summary>Required when the document has several operations.</summary>
    public string? OperationName { get; init; }
}

/// <summary>The operation type of a GraphQL document's chosen operation.</summary>
public enum GraphQlOperationType
{
    Query,
    Mutation,
    Subscription,
}

/// <summary>Limits and redirect handling of one call.</summary>
/// <param name="Limits">Already lowered by the call and, for remote clients, by their policy.</param>
public sealed record ApiCallOptions(ApiLimits Limits)
{
    /// <summary>
    /// A secret to use instead of the stored one (PLAN 7i): only the APIs page's Test sets it,
    /// for a secret typed but not saved; tools never do. The client treats it exactly like a
    /// stored secret, redaction included. Null uses the stored secret.
    /// </summary>
    public string? SecretOverride { get; init; }
}

/// <summary>
/// An API's answer. A non-2xx status is a result, not an error, so the agent sees the API's
/// message. Secrets the response repeats are replaced with <c>[redacted]</c>.
/// </summary>
/// <param name="Status">HTTP status code.</param>
/// <param name="Headers">Selected response headers only (<c>Content-Type</c>, <c>Link</c>, <c>ETag</c>, <c>Location</c>, rate-limit headers).</param>
/// <param name="ContentType">Media type without parameters, or null.</param>
/// <param name="Json">The body parsed as JSON when it is JSON and fits the byte cap; else null.</param>
/// <param name="Text">The body as text when it is text but not JSON (truncated at the cap), else null.</param>
/// <param name="Truncated">True when the body was larger than the cap (<see cref="Json"/> is then null and <see cref="Text"/> holds the start).</param>
/// <param name="Bytes">Body bytes received (up to the cap plus one).</param>
public sealed record ApiResponse(
    int Status,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    string? ContentType,
    JsonNode? Json,
    string? Text,
    bool Truncated,
    long Bytes,
    long ElapsedMs);

/// <summary>
/// Sends requests to API sources with every guard of PLAN 7g: only the configured origin and
/// paths, no agent-set authentication or Host headers, same-origin redirects for reads only,
/// limits, rate limit, redaction. Approval is not its job: callers decide reads and writes
/// with <see cref="Classify"/> and ask the user first. Failures throw
/// <see cref="LocalMcpException"/>: <see cref="ErrorCode.Usage"/> for a refused request,
/// <see cref="ErrorCode.ConnectionFailed"/> (DNS, TLS, refused, authentication setup),
/// <see cref="ErrorCode.Timeout"/>, <see cref="ErrorCode.Cancelled"/>.
/// </summary>
public interface IApiClient
{
    /// <summary>Read or write, from the method and <see cref="ApiSource.ReadPostPaths"/>. Throws <see cref="ErrorCode.Usage"/> for a method not allowed at all.</summary>
    ApiOperation Classify(ApiSource source, ApiRequest request);

    /// <summary>The operation type of <paramref name="request"/>'s chosen operation; <see cref="ErrorCode.Usage"/> when the document does not parse or the operation is ambiguous.</summary>
    GraphQlOperationType ParseOperation(GraphQlRequest request);

    /// <summary>
    /// The URL the request would go to (joined, normalised and checked), with secret query
    /// values replaced by <c>[redacted]</c>: for approval prompts and the activity log.
    /// </summary>
    string DisplayUrl(ApiSource source, ApiRequest request);

    /// <summary>
    /// Runs every check <see cref="SendAsync"/> makes before sending (method, URL and path
    /// rules, headers and their values, body form and size) and throws the same
    /// <see cref="ErrorCode.Usage"/>, without sending anything (PLAN 7i). Callers run it before
    /// asking the user, so the user is never asked about a request that would be refused.
    /// </summary>
    void Check(ApiSource source, ApiRequest request) { }

    /// <summary>As <see cref="Check(ApiSource, ApiRequest)"/> for a GraphQL request (document size and form, variables).</summary>
    void Check(ApiSource source, GraphQlRequest request) { }

    Task<ApiResponse> SendAsync(ApiSource source, ApiRequest request, ApiCallOptions options, CancellationToken cancellationToken);

    /// <summary>POSTs the GraphQL request to the endpoint. GraphQL <c>errors</c> come back in <see cref="ApiResponse.Json"/>. Subscriptions are refused.</summary>
    Task<ApiResponse> GraphQlAsync(ApiSource source, GraphQlRequest request, ApiCallOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// A summary of what the API offers: for REST the OpenAPI document's operations (paths,
    /// methods, parameters, short descriptions), for GraphQL the introspected schema's types
    /// and fields. <paramref name="detail"/> narrows it to one path prefix or one type, in
    /// full. <see cref="ErrorCode.ApiError"/> when the API has no usable description.
    /// </summary>
    Task<JsonNode> DescribeAsync(ApiSource source, string? detail, ApiCallOptions options, CancellationToken cancellationToken);
}

/// <summary>How a load follows pages (PLAN 7g).</summary>
public enum ApiPaginationStyle
{
    /// <summary>One request only.</summary>
    None,

    /// <summary>Follows <c>Link: &lt;...&gt;; rel="next"</c> (same origin and allowed paths only).</summary>
    LinkHeader,

    /// <summary>Reads the next cursor from <see cref="ApiPagination.CursorPath"/> in the response and sends it as <see cref="ApiPagination.Parameter"/>.</summary>
    Cursor,

    /// <summary>Sends page numbers in <see cref="ApiPagination.Parameter"/>, from <see cref="ApiPagination.Start"/> (default 1).</summary>
    Page,

    /// <summary>Sends offsets in <see cref="ApiPagination.Parameter"/>, from <see cref="ApiPagination.Start"/> (default 0), stepping by the records received.</summary>
    Offset,
}

/// <summary>Pagination of an API load. A load stops at an empty page, at the load ceiling or at <see cref="MaxPages"/>.</summary>
public sealed record ApiPagination(ApiPaginationStyle Style)
{
    /// <summary>The query parameter that carries the cursor, page number or offset.</summary>
    public string? Parameter { get; init; }

    /// <summary>Cursor: a dotted path in the response JSON (<c>meta.next_cursor</c>); null or empty there ends the load.</summary>
    public string? CursorPath { get; init; }

    /// <summary>Page or offset to start from.</summary>
    public long? Start { get; init; }

    /// <summary>Optional page size parameter and value sent with every request.</summary>
    public string? SizeParameter { get; init; }

    public int? Size { get; init; }

    public int MaxPages { get; init; } = 100;
}

/// <summary>
/// A load from an API into a workspace table (the API form of <c>workspace_load</c>). Exactly
/// one of <see cref="Request"/> (a read: GET or a read POST) and <see cref="GraphQl"/> (a query)
/// is set.
/// </summary>
/// <param name="Table">The workspace table to create.</param>
public sealed record ApiLoadRequest(string Table)
{
    public ApiRequest? Request { get; init; }

    public GraphQlRequest? GraphQl { get; init; }

    public ApiPagination Pagination { get; init; } = new(ApiPaginationStyle.None);

    /// <summary>A dotted path to the array of records in each response (<c>data.items</c>); null when the body itself is the array (or one object).</summary>
    public string? RecordsPath { get; init; }

    public bool Replace { get; init; }

    public RequestedLoadLimits? Limits { get; init; }
}

/// <param name="Pages">Requests that returned records.</param>
/// <param name="IgnoredFields">Top-level fields seen after the columns were fixed, which were left out (at most 20 names).</param>
public sealed record ApiLoadResult(WorkspaceTableInfo Table, bool Truncated, int Pages, IReadOnlyList<string> IgnoredFields, long ElapsedMs);

/// <summary>
/// Streams an API's records into a workspace table: top-level fields become columns (nested
/// objects and arrays as JSON text), and the table records the API source as its origin
/// (<see cref="SourceKind.Api"/>). The rows never pass through the model.
/// </summary>
public interface IApiWorkspaceLoader
{
    Task<ApiLoadResult> LoadAsync(IWorkspace workspace, ApiSource source, ApiLoadRequest request, CancellationToken cancellationToken);
}
