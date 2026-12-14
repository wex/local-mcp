using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Annotations of the workspace tools: the workspace is the session's own scratch database,
/// invisible to the user and to other sessions and deleted when the session ends. Tools that
/// change it (<c>workspace_load</c>, <c>workspace_import</c>, <c>workspace_query</c>) are
/// therefore not read-only, but not destructive either: replacing or dropping a scratch table
/// destroys nothing of the user's. Only <c>workspace_export</c> and <c>workspace_save</c> write
/// what the user keeps (a file, a saved workspace), and with <c>overwrite</c> they replace one, so
/// they alone are destructive. <c>workspace_open</c> only reads a saved workspace or file.
/// </remarks>
[McpServerToolType]
internal static class WorkspaceLoadTool
{
    public const string Name = "workspace_load";

    [McpServerTool(Name = Name, Title = "Load a query result or API data into the workspace", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Stores a whole result as a table in this session's workspace, a private DuckDB database, without sending the
        rows to you. Use it instead of db_query or api_get when the result is too large for the conversation (a
        result with 'truncated': true), when you want to keep a result for several analyses, or to combine data from
        different sources; then work on the table with workspace_query, or write it to a file with workspace_export.
        Two forms; give exactly one:
        - Database: 'profile' and 'sql'. The statement runs read-only on the source exactly like db_query: the
          profile's SQL dialect, one statement, values in 'params' with ? placeholders. Source types are kept exactly
          (DECIMAL stays DECIMAL, timestamps keep their zone).
        - API (list_apis): 'api' and either 'path' (a REST read: GET, or method POST with a JSON 'body' on a path the
          API lists as read_post_paths; 'query' and 'headers' as for api_get) or 'graphql' (a GraphQL query, with
          'variables'). 'records_path' is the dotted path to the array of records in each response (for example
          data.items; leave it out when the body itself is the array). 'paginate' follows pages: {"style": "link"}
          follows Link rel="next" headers; {"style": "cursor", "parameter": "cursor", "cursor_path":
          "meta.next_cursor"} sends the next cursor read from each response; {"style": "page", "parameter": "page"}
          or {"style": "offset", "parameter": "offset"} count pages or records, from 'start'; 'size_parameter' and
          'size' send a page size with every request; 'max_pages' caps the pages (default 100). Loading stops at an
          empty page. Top-level fields of the records become columns (BIGINT, DOUBLE, BOOLEAN or VARCHAR; nested
          objects and arrays as JSON text); fields that first appear after the first page are left out and listed in
          ignored_fields.
        Loading has its own limits per profile or API (rows, bytes, time; usually far above a single result's);
        max_rows, max_bytes and timeout_seconds can only lower them. When a row, byte or page limit is reached the
        rows loaded so far are kept and 'truncated' is true; reaching the workspace size cap fails with
        LIMIT_EXCEEDED. A table that already exists fails with USAGE unless 'replace' is true. Returns table, columns
        (name, DuckDB type), row_count, truncated and elapsed_ms, and for an API load pages and ignored_fields.
        """)]
    public static Task<CallToolResult> Load(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        IWorkspaceLoader loader,
        ApiAccess apis,
        ClientPolicies policies,
        McpServer server,
        [Description("Name of the workspace table to create: a letter or _ followed by letters, digits or _ (at most 63 characters, case-insensitive).")] string table,
        [Description("Database form: profile name from list_profiles; the source database.")] string? profile = null,
        [Description("Database form: one read-only SQL statement in the profile's dialect, with ? placeholders for values.")] string? sql = null,
        [Description("Database form: values for the ? placeholders, in order. Each is a string, number, boolean or null.")] JsonElement[]? @params = null,
        [Description("API form: API name from list_apis; the source API.")] string? api = null,
        [Description("API form (REST): path relative to the API's base URL.")] string? path = null,
        [Description("API form (REST): query parameters as an object, sent with every page.")] JsonElement? query = null,
        [Description("API form (REST): request headers as an object; only those list_apis allows.")] JsonElement? headers = null,
        [Description("API form (REST): GET (default) or POST for a POST path that only reads.")] string? method = null,
        [Description("API form (REST): JSON body of a read POST.")] JsonElement? body = null,
        [Description("API form (GraphQL): a GraphQL query document.")] string? graphql = null,
        [Description("API form (GraphQL): values of the query's variables, as an object.")] JsonElement? variables = null,
        [Description("API form: how to follow pages, an object with style (none, link, cursor, page or offset), parameter, cursor_path, start, size_parameter, size and max_pages.")] JsonElement? paginate = null,
        [Description("API form: dotted path to the array of records in each response, for example data.items.")] string? records_path = null,
        [Description("Replace the table if it already exists. Default false.")] bool replace = false,
        [Description("Load at most this many rows. Can only lower the load limit.")] long? max_rows = null,
        [Description("Stop loading after about this many bytes of data. Can only lower the load limit.")] long? max_bytes = null,
        [Description("Timeout for the whole load in seconds. Can only lower the load limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var apiForm = ToolArguments.Optional(api) is not null;
        var call = apiForm
            ? new ToolCall(session, Name)
            {
                Profile = api,
                Statement = ToolArguments.Optional(graphql) ?? $"{(string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant())} {path}",
                ParametersJson = ToolArguments.Optional(graphql) is not null ? ApiArguments.CompactJson(variables) : ApiArguments.CompactJson(body),
                ArgumentsJson = ApiArguments.LogArguments(
                    ("api", api),
                    ("table", table),
                    ("query", query),
                    ("headers", headers),
                    ("paginate", paginate),
                    ("records_path", records_path),
                    ("replace", replace),
                    ("max_rows", max_rows),
                    ("max_bytes", max_bytes),
                    ("timeout_seconds", timeout_seconds)),
            }
            : new ToolCall(session, Name)
            {
                Profile = profile,
                Statement = sql,
                ParametersJson = ToolArguments.ParametersJson(@params),
                ArgumentsJson = ToolArguments.ArgumentsJson(("table", table), ("replace", replace), ("max_rows", max_rows), ("max_bytes", max_bytes), ("timeout_seconds", timeout_seconds)),
            };

        return executor.RunAsync<object>(
            call,
            server,
            async ct =>
            {
                var policy = policies.For(session);
                if (apiForm)
                {
                    if (ToolArguments.Optional(profile) is not null || ToolArguments.Optional(sql) is not null || @params is { Length: > 0 })
                    {
                        throw new LocalMcpException(ErrorCode.Usage, BothForms);
                    }

                    return await LoadFromApiAsync(call, session, workspaces, apis, policy, table, path, query, headers, method, body, graphql, variables, paginate, records_path, replace, max_rows, max_bytes, timeout_seconds, ct).ConfigureAwait(false);
                }

                if (ToolArguments.Optional(path) is not null || ToolArguments.Optional(graphql) is not null || ToolArguments.Optional(records_path) is not null
                    || IsGiven(paginate) || IsGiven(query) || IsGiven(body) || IsGiven(variables) || IsGiven(headers))
                {
                    throw new LocalMcpException(ErrorCode.Usage, "'path', 'graphql', 'query', 'headers', 'body', 'variables', 'paginate' and 'records_path' belong to the API form: pass them with 'api' (from list_apis), not with 'profile'.");
                }

                if (ToolArguments.Optional(profile) is null && ToolArguments.Optional(sql) is null)
                {
                    throw new LocalMcpException(ErrorCode.Usage, "Pass 'profile' and 'sql' to load from a database, or 'api' with 'path' or 'graphql' to load from an API.");
                }

                var request = new LoadRequest(
                    ToolArguments.Required(profile, nameof(profile)),
                    ToolArguments.Required(sql, nameof(sql)),
                    ToolArguments.ConvertParameters(@params),
                    WorkspaceArguments.Table(table),
                    replace,
                    WorkspaceArguments.LoadLimits(max_rows, max_bytes, timeout_seconds));

                var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);

                // Where the loader resolves the profile: one outside a remote client's policy
                // fails as a missing one does there, and the client's caps lower the limits. An
                // unknown name that is an API the session may see gets a hint to use the API form.
                request = request with { Limits = policy.Cap(request.Limits) };
                var result = await apis.HintApiAsync(
                    policy,
                    request.Profile,
                    () =>
                    {
                        policy.CheckProfile(request.Profile);
                        return loader.LoadAsync(workspace, request, ct);
                    },
                    ct).ConfigureAwait(false);
                call.RowCount = result.Table.RowCount;
                return LoadOutput.From(result);
            },
            cancellationToken);
    }

    private const string BothForms =
        "Pass either 'profile' and 'sql' (a database) or 'api' (an API from list_apis), not both.";

    private static async Task<object> LoadFromApiAsync(
        ToolCall call,
        ClientSession session,
        IWorkspaceManager workspaces,
        ApiAccess apis,
        SessionPolicy policy,
        string table,
        string? path,
        JsonElement? query,
        JsonElement? headers,
        string? method,
        JsonElement? body,
        string? graphql,
        JsonElement? variables,
        JsonElement? paginate,
        string? recordsPath,
        bool replace,
        long? maxRows,
        long? maxBytes,
        int? timeoutSeconds,
        CancellationToken ct)
    {
        var name = WorkspaceArguments.Table(table);
        var document = ToolArguments.Optional(graphql);
        var restPath = ToolArguments.Optional(path);
        if ((document is null) == (restPath is null))
        {
            throw new LocalMcpException(ErrorCode.Usage, "An API load needs either 'path' (a REST read) or 'graphql' (a GraphQL query), not both.");
        }

        if (document is not null && (IsGiven(query) || IsGiven(headers) || IsGiven(body) || ToolArguments.Optional(method) is not null))
        {
            throw new LocalMcpException(ErrorCode.Usage, "'query', 'headers', 'method' and 'body' belong to a REST load with 'path'; a GraphQL load takes 'graphql' and 'variables'.");
        }

        if (document is null && IsGiven(variables))
        {
            throw new LocalMcpException(ErrorCode.Usage, "'variables' belong to a GraphQL load with 'graphql'.");
        }

        var verb = ToolArguments.Optional(method)?.Trim().ToUpperInvariant() ?? "GET";
        var request = new ApiLoadRequest(name)
        {
            Request = restPath is null
                ? null
                : new ApiRequest(verb, restPath)
                {
                    Query = ApiArguments.Query(query),
                    Headers = ApiArguments.Headers(headers),
                    Body = ApiArguments.Body(body, form: null),
                },
            GraphQl = document is null ? null : new GraphQlRequest(document) { Variables = ApiArguments.Variables(variables) },
            Pagination = Pagination(paginate),
            RecordsPath = ToolArguments.Optional(recordsPath),
            Replace = replace,
            Limits = policy.Cap(WorkspaceArguments.LoadLimits(maxRows, maxBytes, timeoutSeconds)),
        };

        var source = await apis.ResolveAsync(policy, call.Profile, ct).ConfigureAwait(false);
        call.Profile = source.Name;
        if (request.Request is { } rest && source.Kind == ApiKind.Rest)
        {
            call.Statement = $"{verb} {apis.Client.DisplayUrl(source, rest)}";
        }

        var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);
        var result = await apis.Loader.LoadAsync(workspace, source, request, ct).ConfigureAwait(false);
        call.RowCount = result.Table.RowCount;
        return ApiLoadOutput.From(result);
    }

    /// <summary>The <c>paginate</c> argument; no pagination when it is not given.</summary>
    internal static ApiPagination Pagination(JsonElement? paginate)
    {
        if (!IsGiven(paginate))
        {
            return new ApiPagination(ApiPaginationStyle.None);
        }

        var element = paginate!.Value;
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The argument 'paginate' must be an object, for example {\"style\": \"page\", \"parameter\": \"page\"}.");
        }

        string? style = null, parameter = null, cursorPath = null, sizeParameter = null;
        long? start = null;
        int? size = null, maxPages = null;
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case "style":
                    style = Text(property);
                    break;
                case "parameter":
                    parameter = Text(property);
                    break;
                case "cursor_path":
                    cursorPath = Text(property);
                    break;
                case "size_parameter":
                    sizeParameter = Text(property);
                    break;
                case "start":
                    start = Number(property);
                    break;
                case "size":
                    size = Number(property) is { } n ? (int)Math.Clamp(n, int.MinValue, int.MaxValue) : null;
                    break;
                case "max_pages":
                    maxPages = Number(property) is { } pages ? (int)Math.Clamp(pages, int.MinValue, int.MaxValue) : null;
                    break;
                default:
                    throw new LocalMcpException(ErrorCode.Usage, $"'paginate' has an unknown field '{ApiAccess.Shorten(property.Name, 40)}'. The fields are style, parameter, cursor_path, start, size_parameter, size and max_pages.");
            }
        }

        var kind = style?.Trim().ToLowerInvariant() switch
        {
            null or "" or "none" => ApiPaginationStyle.None,
            "link" or "link_header" => ApiPaginationStyle.LinkHeader,
            "cursor" => ApiPaginationStyle.Cursor,
            "page" => ApiPaginationStyle.Page,
            "offset" => ApiPaginationStyle.Offset,
            _ => throw new LocalMcpException(ErrorCode.Usage, $"'paginate.style' must be none, link, cursor, page or offset, not '{ApiAccess.Shorten(style, 40)}'."),
        };

        var pagination = new ApiPagination(kind)
        {
            Parameter = parameter,
            CursorPath = cursorPath,
            Start = start,
            SizeParameter = sizeParameter,
            Size = size,
        };
        return maxPages is { } max ? pagination with { MaxPages = max } : pagination;
    }

    private static string? Text(JsonProperty property) => property.Value.ValueKind switch
    {
        JsonValueKind.String => ToolArguments.Optional(property.Value.GetString()),
        JsonValueKind.Null => null,
        _ => throw new LocalMcpException(ErrorCode.Usage, $"'paginate.{property.Name}' must be a string."),
    };

    private static long? Number(JsonProperty property) => property.Value.ValueKind switch
    {
        JsonValueKind.Number when property.Value.TryGetInt64(out var n) => n,
        JsonValueKind.Null => null,
        _ => throw new LocalMcpException(ErrorCode.Usage, $"'paginate.{property.Name}' must be a whole number."),
    };

    private static bool IsGiven(JsonElement? value) => value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };

    internal sealed record LoadOutput(
        string Table,
        IReadOnlyList<ColumnInfo> Columns,
        long RowCount,
        bool Truncated,
        long ElapsedMs,
        string? Note)
    {
        public static LoadOutput From(LoadResult result) => new(
            result.Table.Name,
            result.Table.Columns,
            result.Table.RowCount,
            result.Truncated,
            result.ElapsedMs,
            result.Truncated
                ? "The load stopped at the max_rows or max_bytes limit; the table holds the rows loaded so far. Narrow the query, or load the rest in parts into other tables."
                : null);
    }

    /// <summary>The result of an API load: like <see cref="LoadOutput"/>, plus the pages read and the fields left out.</summary>
    internal sealed record ApiLoadOutput(
        string Table,
        IReadOnlyList<ColumnInfo> Columns,
        long RowCount,
        bool Truncated,
        int Pages,
        IReadOnlyList<string> IgnoredFields,
        long ElapsedMs,
        string? Note)
    {
        public static ApiLoadOutput From(ApiLoadResult result) => new(
            result.Table.Name,
            result.Table.Columns,
            result.Table.RowCount,
            result.Truncated,
            result.Pages,
            result.IgnoredFields,
            result.ElapsedMs,
            result.Truncated
                ? "The load stopped at the max_rows, max_bytes or max_pages limit; the table holds the rows loaded so far. Narrow the request (filters in 'query'), or raise paginate.max_pages within the load limits."
                : null);
    }
}
