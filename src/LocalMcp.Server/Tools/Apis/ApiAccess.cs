using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;

namespace LocalMcp.Server.Tools.Apis;

/// <summary>
/// The API sources as one session meets them (PLAN 7g), shared by the API tools, the API form of
/// <c>workspace_load</c>, the saved-workspace checks and scripts' <c>api.*</c> host calls, so
/// every route applies the same checks:
/// <list type="bullet">
/// <item>A source is found by name at every call. One that does not exist, is not enabled for
/// agents or is outside a remote client's policy fails with <see cref="ErrorCode.UnknownApi"/> in
/// the same words, so a hidden source is not revealed. A name the session knows as a profile gets
/// a <see cref="ErrorCode.Usage"/> hint instead.</item>
/// <item>Limits: the source's response ceiling, lowered by the call and by a remote client's caps.</item>
/// <item>Every request first passes <see cref="IApiClient.Check(ApiSource, ApiRequest)"/> (or its
/// GraphQL form), the checks the client makes before sending (PLAN 7i).</item>
/// <item>Reads go straight to <see cref="IApiClient"/>; writes (HTTP requests other than reads,
/// GraphQL mutations) first pass the <see cref="WriteGate"/>: the source's write mode, the prompt,
/// and for remote clients their policy's writes and the wait, then retry (or the short window).</item>
/// </list>
/// </summary>
/// <remarks>
/// The API services come from Core (WP 9A). They are taken as optional so the server still starts
/// without them (tests, older composition); a call then fails with <see cref="ErrorCode.Internal"/>.
/// </remarks>
internal sealed class ApiAccess
{
    internal const string UnavailableMessage = "API sources are not available in this version of local-mcp.";

    private readonly IApiSourceStore? _store;
    private readonly IApiClient? _client;
    private readonly IApiWorkspaceLoader? _loader;
    private readonly IProfileStore? _profiles;
    private readonly WriteGate _gate;

    public ApiAccess(
        IEnumerable<IApiSourceStore> stores,
        IEnumerable<IApiClient> clients,
        IEnumerable<IApiWorkspaceLoader> loaders,
        IEnumerable<IProfileStore> profiles,
        WriteGate gate)
    {
        _store = stores.LastOrDefault();
        _client = clients.LastOrDefault();
        _loader = loaders.LastOrDefault();
        _profiles = profiles.LastOrDefault();
        _gate = gate;
    }

    /// <summary>The API source store, or null when the app has none.</summary>
    public IApiSourceStore? Store => _store;

    public IApiClient Client => _client ?? throw Unavailable();

    public IApiWorkspaceLoader Loader => _loader ?? throw Unavailable();

    /// <summary>The sources the session may see: enabled for agents and, for a remote client, on its policy; by name.</summary>
    public async Task<IReadOnlyList<ApiSource>> VisibleAsync(SessionPolicy policy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (_store is null)
        {
            return [];
        }

        var all = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        return all
            .Where(s => s.EnabledForAgents && policy.AllowsApi(s.Name))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The source named <paramref name="name"/>, as it is now. Throws <see cref="ErrorCode.UnknownApi"/>
    /// when the session may not use it (missing, disabled, outside a remote client's policy), or
    /// <see cref="ErrorCode.Usage"/> when the name is a profile the session may use.
    /// </summary>
    public async Task<ApiSource> ResolveAsync(SessionPolicy policy, string? name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var given = ToolArguments.Required(name, "api");
        var source = _store is null ? null : await _store.FindAsync(given, cancellationToken).ConfigureAwait(false);
        if (source is { EnabledForAgents: true } && policy.AllowsApi(source.Name))
        {
            return source;
        }

        // Profiles and API sources share one namespace, so a name is never both.
        if (source is null && policy.AllowsProfile(given) && _profiles is not null
            && await FindQuietlyAsync(() => _profiles.FindAsync(given, cancellationToken)).ConfigureAwait(false) is { EnabledForAgents: true } profile)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{profile.Name}' is a database profile, not an API. Use db_query and the other db_* tools (or workspace_load with 'profile' and 'sql') for it; list_apis shows the APIs.");
        }

        throw UnknownApi(given);
    }

    /// <summary>
    /// For the routes that take a profile name (the <c>db_*</c> tools, <c>workspace_load</c>'s
    /// database form, scripts' <c>open</c> and database calls): runs <paramref name="body"/>, and
    /// when it fails with <see cref="ErrorCode.UnknownProfile"/> for a name that is an API source
    /// the session may see (enabled for agents and, for a remote client, on its policy), fails
    /// with the same code and message plus a hint that it is an API (PLAN 7i). A name the session
    /// may not see gets the unchanged error, so a hidden API is not revealed.
    /// </summary>
    public async Task<T> HintApiAsync<T>(SessionPolicy policy, string? profile, Func<Task<T>> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.UnknownProfile && !string.IsNullOrWhiteSpace(profile) && _store is not null && policy.AllowsApi(profile))
        {
            // Only a hint: an API file that cannot be read must not change the error.
            if (await FindQuietlyAsync(() => _store.FindAsync(profile, cancellationToken)).ConfigureAwait(false) is { EnabledForAgents: true } source)
            {
                throw new LocalMcpException(ErrorCode.UnknownProfile, $"{ex.Message} {ApiHint(source.Name)}", ex);
            }

            throw;
        }
    }

    /// <summary>What <see cref="HintApiAsync"/> adds to the <see cref="ErrorCode.UnknownProfile"/> message.</summary>
    internal static string ApiHint(string api) =>
        $"'{api}' is an API, not a database profile: list_apis shows the APIs. Read it with api_get or graphql (or load it with workspace_load and 'api'), and change data with api_request (api.get, api.graphql and api.request in a script).";

    /// <summary>
    /// Every API source, or none when the store cannot be read (its file is unusable): for checks
    /// that must not fail because of the API file, and that fail closed without it (a saved
    /// workspace with API sources is then refused to remote clients).
    /// </summary>
    public async Task<IReadOnlyList<ApiSource>> ListOrNoneAsync(CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            return [];
        }

        try
        {
            return await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Internal)
        {
            return [];
        }
    }

    private static async Task<T?> FindQuietlyAsync<T>(Func<Task<T?>> find)
        where T : class
    {
        try
        {
            return await find().ConfigureAwait(false);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Internal)
        {
            return null;
        }
    }

    internal static LocalMcpException UnknownApi(string? name) => new(ErrorCode.UnknownApi, SessionPolicy.UnknownApiMessage(name));

    /// <summary>The limits of one call: the source's ceiling lowered by the call, then by a remote client's caps.</summary>
    public static ApiCallOptions Options(SessionPolicy policy, ApiSource source, RequestedLimits? requested)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(source);
        return new ApiCallOptions(policy.Cap(source.ResponseCeiling.LowerTo(requested)));
    }

    /// <summary>
    /// A read: GET, HEAD, or a POST on one of the source's read POST paths. Any other request is
    /// refused with <see cref="ErrorCode.Usage"/> before it is sent.
    /// </summary>
    public async Task<ApiResponse> ReadAsync(SessionPolicy policy, ApiSource source, ApiRequest request, RequestedLimits? requested, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        if (source.Kind != ApiKind.Rest)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is a GraphQL API; send it queries with the graphql tool (api.graphql in a script).");
        }

        var method = request.Method.Trim().ToUpperInvariant();
        if (method is not ("GET" or "HEAD" or "POST"))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"A read uses GET, HEAD or POST, not '{Shorten(request.Method, 20)}'. Changes go through api_request (api.request in a script).");
        }

        // Every check the client makes before sending, for reads too, so every route fails alike.
        request = request with { Method = method };
        Client.Check(source, request);
        if (Client.Classify(source, request) != ApiOperation.Read)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"A POST to this path of the API '{source.Name}' counts as a write: only the POST paths the API lists as read-only (list_apis: read_post_paths) are reads. Send it with api_request (api.request in a script), which asks the user when the API's write mode says so.");
        }

        return await Client.SendAsync(source, request, Options(policy, source, requested), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A write: POST, PUT, PATCH or DELETE, always through the write gate (PLAN 7g, like
    /// <c>db_exec</c>). Every check the client would make before sending
    /// (<see cref="IApiClient.Check(ApiSource, ApiRequest)"/>: URL and path rules, headers and
    /// their values, body form and size) runs before anyone is asked, so a request the client
    /// would refuse fails with <see cref="ErrorCode.Usage"/> and no prompt opens (PLAN 7i).
    /// </summary>
    public async Task<(ApiResponse Response, WriteAuthorization Authorization)> WriteAsync(ApiWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var (session, policy, source, request) = (write.Session, write.Policy, write.Source, write.Request);
        policy.CheckApiWrites();
        if (source.Kind != ApiKind.Rest)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is a GraphQL API; send mutations with the graphql tool (api.graphql in a script).");
        }

        var method = request.Method.Trim().ToUpperInvariant();
        if (method is not ("POST" or "PUT" or "PATCH" or "DELETE"))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The method must be POST, PUT, PATCH or DELETE, not '{Shorten(request.Method, 20)}'. Reads go through api_get (api.get in a script).");
        }

        request = request with { Method = method };

        // Checked before the prompt, so the user is never asked about a request that is refused.
        Client.Check(source, request);
        var url = Client.DisplayUrl(source, request);
        var approval = new ApprovalRequest(
            session.DisplayName,
            session.SessionId,
            write.PromptTool,
            source.Name,
            HttpStatement(method, url, request.Headers),
            ApiArguments.BodyJson(request.Body) ?? "null",
            session.Origin,
            Kind: ApprovalKind.Http);
        var authorization = await _gate.AuthorizeApiAsync(source, approval, ApiArguments.HeadersKey(request.Headers), write.PreApproval, write.RemoteWait, write.Clock, cancellationToken).ConfigureAwait(false);
        var response = await Client.SendAsync(source, request, Options(policy, source, write.Limits), cancellationToken).ConfigureAwait(false);
        return (response, authorization);
    }

    /// <summary>
    /// A GraphQL request: a query reads, a mutation is a write through the write gate, a
    /// subscription is refused. Every check the client would make before sending
    /// (<see cref="IApiClient.Check(ApiSource, GraphQlRequest)"/>) runs first, so a mutation the
    /// client would refuse never reaches a prompt. Returns the authorization of a mutation, null
    /// for a query.
    /// </summary>
    public async Task<(ApiResponse Response, WriteAuthorization? Authorization)> GraphQlAsync(ApiGraphQl call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var (session, policy, source, request) = (call.Session, call.Policy, call.Source, call.Request);
        if (source.Kind != ApiKind.GraphQl)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is not a GraphQL API; use api_get and api_request with paths (api.get and api.request in a script).");
        }

        Client.Check(source, request);
        var operation = Client.ParseOperation(request);
        WriteAuthorization? authorization = null;
        switch (operation)
        {
            case GraphQlOperationType.Query:
                break;

            case GraphQlOperationType.Mutation:
                policy.CheckApiWrites();
                var approval = new ApprovalRequest(
                    session.DisplayName,
                    session.SessionId,
                    call.PromptTool,
                    source.Name,
                    GraphQlStatement(request),
                    request.Variables?.ToJsonString() ?? "null",
                    session.Origin,
                    Kind: ApprovalKind.GraphQl);
                authorization = await _gate.AuthorizeApiAsync(source, approval, request.OperationName ?? string.Empty, call.PreApproval, call.RemoteWait, call.Clock, cancellationToken).ConfigureAwait(false);
                break;

            default:
                throw new LocalMcpException(ErrorCode.Usage, "GraphQL subscriptions are not supported; send a query or a mutation.");
        }

        var response = await Client.GraphQlAsync(source, request, Options(policy, source, call.Limits), cancellationToken).ConfigureAwait(false);
        return (response, authorization);
    }

    /// <summary>
    /// What the user approves for an HTTP write: the method and URL, then the agent's own
    /// headers one per line (sorted), so nothing that is sent is hidden from the prompt.
    /// </summary>
    internal static string HttpStatement(string method, string url, IReadOnlyDictionary<string, string> headers) =>
        $"{method} {url}" + string.Concat(headers
            .OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
            .Select(h => $"\n{h.Key}: {h.Value}"));

    /// <summary>The document, with the chosen operation named in a leading comment when the agent named one.</summary>
    internal static string GraphQlStatement(GraphQlRequest request) =>
        request.OperationName is { Length: > 0 } operation
            ? $"# operation: {operation}\n{request.Query}"
            : request.Query;

    internal static string Shorten(string? value, int max = 80) =>
        value is null ? string.Empty : value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "...");

    private static LocalMcpException Unavailable() => new(ErrorCode.Internal, UnavailableMessage);
}

/// <summary>One HTTP write for <see cref="ApiAccess.WriteAsync"/>.</summary>
/// <param name="PromptTool">What the approval prompt names as the tool (<c>api_request</c>, <c>run_js</c>, <c>run_saved_script: name</c>).</param>
/// <param name="Limits">The call's own limits, or null.</param>
/// <param name="PreApproval">A saved script's standing approval, or null.</param>
/// <param name="RemoteWait">For a remote session, how the write waits for the user; null for a local one.</param>
/// <param name="Clock">Measures the time spent waiting for the user's answer (a script host's <see cref="IScriptHost.ApprovalWait"/>), or null.</param>
internal sealed record ApiWrite(
    ClientSession Session,
    SessionPolicy Policy,
    ApiSource Source,
    ApiRequest Request,
    string PromptTool,
    RequestedLimits? Limits,
    WritePreApproval? PreApproval,
    RemoteWriteWait? RemoteWait,
    ApprovalClock? Clock = null);

/// <summary>One GraphQL request for <see cref="ApiAccess.GraphQlAsync"/>; the fields are those of <see cref="ApiWrite"/>.</summary>
internal sealed record ApiGraphQl(
    ClientSession Session,
    SessionPolicy Policy,
    ApiSource Source,
    GraphQlRequest Request,
    string PromptTool,
    RequestedLimits? Limits,
    WritePreApproval? PreApproval,
    RemoteWriteWait? RemoteWait,
    ApprovalClock? Clock = null);
