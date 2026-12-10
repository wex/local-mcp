using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace.Loading;

namespace LocalMcp.Core.Apis;

/// <summary>
/// The API form of <c>workspace_load</c> (PLAN 7g): reads pages from an API source through
/// <see cref="IApiClient"/> (so every guard, the rate limit and redaction apply) and streams the
/// records into a workspace table that records the source as its origin.
/// </summary>
/// <remarks>
/// <para>Records: the array at <see cref="ApiLoadRequest.RecordsPath"/> (a single object is one
/// record; a value that is not an object becomes a record with one field, <c>value</c>).
/// Columns are the top-level fields of the first page's records, in the order they first
/// appear among up to <see cref="SampleRecords"/> of them; names that differ only in case get a
/// suffix (<c>_2</c>). Fields seen later that are not columns are left out and reported in
/// <see cref="ApiLoadResult.IgnoredFields"/> (at most 20 names).</para>
/// <para>Types, from the sampled values: only integers within ±2^53 → BIGINT; numbers (with an
/// integer, a fraction or an exponent) → DOUBLE; only booleans → BOOLEAN; anything else (strings,
/// objects, arrays, mixed kinds, integers beyond ±2^53) → VARCHAR, with objects and arrays as
/// JSON text and numbers as written. A later value that does not fit its column's type (a
/// string in a BIGINT column, a fraction in a BIGINT column, a number in a BOOLEAN column) is
/// stored as NULL.</para>
/// <para>Limits: the source's <see cref="ApiSource.LoadCeiling"/> lowered by the request. Rows and
/// bytes (the loaded values' size, as for database loads) truncate the load and keep what was
/// loaded; the timeout covers the whole load and fails it with <see cref="ErrorCode.Timeout"/>.
/// Each page may be at most <see cref="MaxPageBytes"/>. A page with an error status fails the
/// load with <see cref="ErrorCode.ApiError"/>, the status and a short redacted excerpt of the
/// body.</para>
/// </remarks>
internal sealed class ApiWorkspaceLoader : IApiWorkspaceLoader
{
    public const int SampleRecords = 1000;
    public const int MaxColumns = 1000;
    public const int MaxIgnoredNames = 20;
    public const long MaxPageBytes = 16L * 1024 * 1024;
    public const int MaxPagesCap = 10_000;

    private const long MaxSafeInteger = 9_007_199_254_740_992;

    private readonly IApiClient _client;
    private readonly TimeProvider _time;

    public ApiWorkspaceLoader(IApiClient client, TimeProvider time)
    {
        _client = client;
        _time = time;
    }

    public async Task<ApiLoadResult> LoadAsync(IWorkspace workspace, ApiSource source, ApiLoadRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(request);
        Check(source, request);

        var started = _time.GetTimestamp();
        var limits = source.LoadCeiling.LowerTo(request.Limits);
        using var timer = new CancellationTokenSource(limits.Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        try
        {
            var (table, truncated, pages, ignored) = await RunAsync(workspace, source, request, limits, started, linked.Token).ConfigureAwait(false);
            return new ApiLoadResult(table, truncated, pages, ignored, (long)_time.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception e) when (timer.IsCancellationRequested && !cancellationToken.IsCancellationRequested
            && (e is OperationCanceledException || e is LocalMcpException { Code: ErrorCode.Cancelled or ErrorCode.Timeout }))
        {
            throw new LocalMcpException(ErrorCode.Timeout, $"The load from the API '{source.Name}' did not finish within {ApiClient.Seconds(limits.Timeout)} s.", e);
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.Cancelled, $"The load from the API '{source.Name}' was cancelled.", e);
        }
    }

    private void Check(ApiSource source, ApiLoadRequest request)
    {
        if (!WorkspaceNames.IsValidTable(request.Table))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{request.Table}' is not a valid workspace table name: use 1-{WorkspaceNames.MaxLength} letters, digits and underscores, starting with a letter or underscore.");
        }

        if ((request.Request is null) == (request.GraphQl is null))
        {
            throw new LocalMcpException(ErrorCode.Usage, "A load from an API needs either a path (a GET or a read POST) or a GraphQL query, not both.");
        }

        if (request.Request is { } rest)
        {
            if (source.Kind != ApiKind.Rest)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is a GraphQL API; load from it with a GraphQL query.");
            }

            if (_client.Classify(source, rest) != ApiOperation.Read)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"A load only reads: use GET, or POST on a path the API '{source.Name}' lists as read-only.");
            }

            if (string.Equals(rest.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                throw new LocalMcpException(ErrorCode.Usage, "A HEAD request has no body to load.");
            }
        }
        else
        {
            if (source.Kind != ApiKind.GraphQl)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The API '{source.Name}' is not a GraphQL API; load from it with a path.");
            }

            if (_client.ParseOperation(request.GraphQl!) != GraphQlOperationType.Query)
            {
                throw new LocalMcpException(ErrorCode.Usage, "A load only reads: the GraphQL operation must be a query.");
            }
        }

        var pagination = request.Pagination ?? new ApiPagination(ApiPaginationStyle.None);
        if (!Enum.IsDefined(pagination.Style))
        {
            throw new LocalMcpException(ErrorCode.Usage, "The pagination style is not known.");
        }

        if (pagination.MaxPages is < 1 or > MaxPagesCap)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The page cap must be between 1 and {MaxPagesCap}.");
        }

        if (pagination.Style is ApiPaginationStyle.Cursor or ApiPaginationStyle.Page or ApiPaginationStyle.Offset && string.IsNullOrWhiteSpace(pagination.Parameter))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"{pagination.Style} pagination needs the parameter that carries the {pagination.Style.ToString().ToLowerInvariant()}.");
        }

        if (pagination.Style == ApiPaginationStyle.Cursor && string.IsNullOrWhiteSpace(pagination.CursorPath))
        {
            throw new LocalMcpException(ErrorCode.Usage, "Cursor pagination needs the path of the next cursor in the response (for example meta.next_cursor).");
        }

        if (pagination.Style == ApiPaginationStyle.LinkHeader && request.GraphQl is not null)
        {
            throw new LocalMcpException(ErrorCode.Usage, "A GraphQL load cannot follow Link headers; use cursor, page or offset pagination.");
        }

        if ((pagination.SizeParameter is null) != (pagination.Size is null) || pagination.Size is <= 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, "A page size needs both the parameter name and a positive size.");
        }

        if (pagination.Start is < 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The first page or offset cannot be negative.");
        }
    }

    private async Task<(WorkspaceTableInfo Table, bool Truncated, int Pages, IReadOnlyList<string> Ignored)> RunAsync(
        IWorkspace workspace, ApiSource source, ApiLoadRequest request, LoadLimits limits, long started, CancellationToken token)
    {
        var pagination = request.Pagination ?? new ApiPagination(ApiPaginationStyle.None);
        var state = new PageState(request, pagination);
        var ignored = new List<string>();
        var ignoredSet = new HashSet<string>(StringComparer.Ordinal);
        Columns? columns = null;
        IWorkspaceTableWriter? writer = null;
        var pages = 0;
        long rows = 0;
        long bytes = 0;
        var truncated = false;
        try
        {
            for (var page = 0; ; page++)
            {
                if (page >= pagination.MaxPages)
                {
                    truncated = true;
                    break;
                }

                var left = limits.Timeout - _time.GetElapsedTime(started);
                var options = new ApiCallOptions(new ApiLimits(MaxPageBytes, left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1)));
                var response = await state.SendAsync(_client, source, options, token).ConfigureAwait(false);
                var body = CheckPage(source, response, page);
                var records = Records(source, body, request.RecordsPath, first: page == 0);
                if (records.Count == 0)
                {
                    break;
                }

                if (columns is null)
                {
                    columns = Columns.From(records);
                    writer = await workspace.CreateTableAsync(
                        request.Table,
                        columns.Definitions,
                        request.Replace,
                        new SourceProfile(source.Id, source.Name, SourceKind.Api),
                        token).ConfigureAwait(false);
                }

                pages++;
                var values = new object?[columns.Count];
                var stop = false;
                foreach (var record in records)
                {
                    if (limits.MaxRows is { } maxRows && rows >= maxRows)
                    {
                        stop = true;
                        break;
                    }

                    long rowBytes = 0;
                    Array.Clear(values);
                    if (record is JsonObject obj)
                    {
                        foreach (var (key, value) in obj)
                        {
                            if (columns.IndexOf(key) is { } index)
                            {
                                values[index] = columns.Convert(index, value);
                            }
                            else if (ignoredSet.Add(key) && ignored.Count < MaxIgnoredNames)
                            {
                                ignored.Add(key);
                            }
                        }
                    }
                    else if (columns.IndexOf("value") is { } valueIndex)
                    {
                        values[valueIndex] = columns.Convert(valueIndex, record);
                    }

                    foreach (var value in values)
                    {
                        rowBytes += SourceColumns.SizeOf(value);
                    }

                    if (bytes + rowBytes > limits.MaxBytes)
                    {
                        stop = true;
                        break;
                    }

                    writer!.AppendRow(values);
                    rows++;
                    bytes += rowBytes;
                }

                if (stop)
                {
                    truncated = true;
                    break;
                }

                if (!state.Advance(source, response, body, records.Count))
                {
                    break;
                }
            }

            if (writer is null)
            {
                throw new LocalMcpException(ErrorCode.ApiError, $"The API '{source.Name}' returned no records, so no table was created.");
            }

            var table = await writer.CompleteAsync(token).ConfigureAwait(false);
            return (table, truncated, pages, ignored);
        }
        finally
        {
            if (writer is not null)
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static JsonNode? CheckPage(ApiSource source, ApiResponse response, int page)
    {
        if (response.Status is < 200 or >= 300)
        {
            throw new LocalMcpException(ErrorCode.ApiError, string.Create(CultureInfo.InvariantCulture, $"Page {page + 1} from the API '{source.Name}' failed with HTTP {response.Status}.{ApiClient.Excerpt(response)}"));
        }

        if (response.Truncated)
        {
            throw new LocalMcpException(ErrorCode.ApiError, string.Create(CultureInfo.InvariantCulture, $"Page {page + 1} from the API '{source.Name}' is larger than {MaxPageBytes / (1024 * 1024)} MiB; ask for smaller pages."));
        }

        if (response.Json is null)
        {
            throw new LocalMcpException(ErrorCode.ApiError, string.Create(CultureInfo.InvariantCulture, $"Page {page + 1} from the API '{source.Name}' is not JSON ({response.ContentType ?? "no content type"}).{ApiClient.Excerpt(response)}"));
        }

        if (source.Kind == ApiKind.GraphQl && response.Json is JsonObject graph && graph["errors"] is JsonArray { Count: > 0 } errors)
        {
            var message = errors[0] is JsonObject first && first["message"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : errors[0]?.ToJsonString();
            throw new LocalMcpException(ErrorCode.ApiError, string.Create(CultureInfo.InvariantCulture, $"Page {page + 1} from the GraphQL API '{source.Name}' has errors: {ApiUrls.Shorten(message, 200)}"));
        }

        return response.Json;
    }

    private static List<JsonNode?> Records(ApiSource source, JsonNode? body, string? path, bool first)
    {
        var found = Navigate(body, path, out var exists);
        if (!exists)
        {
            if (first)
            {
                throw new LocalMcpException(ErrorCode.ApiError, $"The response of the API '{source.Name}' has no '{path}'; set the records path to the array of records.");
            }

            return [];
        }

        return found switch
        {
            null => [],
            JsonArray array => [.. array],
            JsonObject obj => [obj],
            _ => throw new LocalMcpException(ErrorCode.ApiError, $"'{(string.IsNullOrEmpty(path) ? "The response" : path)}' from the API '{source.Name}' is not an array or object of records."),
        };
    }

    /// <summary>The node at a dotted path (array indexes as numbers); <paramref name="exists"/> is false when a step is missing.</summary>
    internal static JsonNode? Navigate(JsonNode? node, string? path, out bool exists)
    {
        exists = true;
        if (string.IsNullOrWhiteSpace(path))
        {
            return node;
        }

        foreach (var part in path.Split('.'))
        {
            switch (node)
            {
                case JsonObject obj when obj.TryGetPropertyValue(part, out var next):
                    node = next;
                    break;
                case JsonArray array when int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count:
                    node = array[index];
                    break;
                default:
                    exists = false;
                    return null;
            }
        }

        return node;
    }

    /// <summary>The next request of a load, per its pagination style.</summary>
    private sealed class PageState
    {
        private readonly ApiPagination _pagination;
        private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
        private ApiRequest? _rest;
        private GraphQlRequest? _graph;
        private long _number;

        public PageState(ApiLoadRequest load, ApiPagination pagination)
        {
            _pagination = pagination;
            _rest = load.Request;
            _graph = load.GraphQl;
            _number = pagination.Start ?? (pagination.Style == ApiPaginationStyle.Page ? 1 : 0);
            if (pagination.SizeParameter is { } sizeName && pagination.Size is { } size)
            {
                Set(sizeName, size.ToString(CultureInfo.InvariantCulture), number: true);
            }

            if (pagination.Style is ApiPaginationStyle.Page or ApiPaginationStyle.Offset)
            {
                Set(pagination.Parameter!, _number.ToString(CultureInfo.InvariantCulture), number: true);
            }
        }

        public Task<ApiResponse> SendAsync(IApiClient client, ApiSource source, ApiCallOptions options, CancellationToken token) =>
            _rest is not null
                ? client.SendAsync(source, _rest, options, token)
                : client.GraphQlAsync(source, _graph!, options, token);

        /// <summary>Moves to the next page; false when there is none.</summary>
        public bool Advance(ApiSource source, ApiResponse response, JsonNode? body, int records)
        {
            switch (_pagination.Style)
            {
                case ApiPaginationStyle.LinkHeader:
                    {
                        var next = NextLink(response);
                        if (next is null)
                        {
                            return false;
                        }

                        var current = ApiUrls.Build(source, _rest!.Path, _rest.Query, checkAllowedPaths: true);
                        var target = ApiUrls.FromApi(source, current.Uri, next, checkAllowedPaths: true)
                            ?? throw new LocalMcpException(ErrorCode.ApiError, $"The next-page link from the API '{source.Name}' leads outside the API's base URL or allowed paths, so it was not followed.");
                        _rest = _rest with { Path = target.Relative, Query = ApiUrls.ParseQuery(target.Query) };
                        return true;
                    }

                case ApiPaginationStyle.Cursor:
                    {
                        var cursor = Navigate(body, _pagination.CursorPath, out _);
                        var text = cursor switch
                        {
                            null => null,
                            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
                            JsonValue value when value.GetValueKind() == JsonValueKind.Number => value.ToJsonString(),
                            _ => null,
                        };
                        if (string.IsNullOrEmpty(text) || !_cursors.Add(text))
                        {
                            return false;
                        }

                        Set(_pagination.Parameter!, text, number: false);
                        return true;
                    }

                case ApiPaginationStyle.Page:
                    _number++;
                    Set(_pagination.Parameter!, _number.ToString(CultureInfo.InvariantCulture), number: true);
                    return true;

                case ApiPaginationStyle.Offset:
                    _number += records;
                    Set(_pagination.Parameter!, _number.ToString(CultureInfo.InvariantCulture), number: true);
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>Sets a query parameter (REST) or a variable (GraphQL), replacing an earlier value.</summary>
        private void Set(string name, string value, bool number)
        {
            if (_rest is not null)
            {
                var query = _rest.Query.Where(p => !string.Equals(p.Key, name, StringComparison.Ordinal)).Append(new(name, value)).ToList();
                _rest = _rest with { Query = query };
                return;
            }

            var variables = _graph!.Variables?.DeepClone().AsObject() ?? new JsonObject();
            variables[name] = number && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : JsonValue.Create(value);
            _graph = _graph with { Variables = variables };
        }

        /// <summary>The target of <c>Link: &lt;...&gt;; rel="next"</c>, or null.</summary>
        private static string? NextLink(ApiResponse response)
        {
            foreach (var (name, value) in response.Headers)
            {
                if (!string.Equals(name, "Link", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var link in SplitLinks(value))
                {
                    var close = link.IndexOf('>', StringComparison.Ordinal);
                    if (!link.StartsWith('<') || close < 0)
                    {
                        continue;
                    }

                    var target = link[1..close];
                    foreach (var parameter in link[(close + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var equals = parameter.IndexOf('=', StringComparison.Ordinal);
                        if (equals > 0 && string.Equals(parameter[..equals].Trim(), "rel", StringComparison.OrdinalIgnoreCase)
                            && parameter[(equals + 1)..].Trim().Trim('"').Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("next", StringComparer.OrdinalIgnoreCase))
                        {
                            return target;
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>The links of a <c>Link</c> header: commas outside <c>&lt;...&gt;</c> and quotes separate them.</summary>
        private static IEnumerable<string> SplitLinks(string header)
        {
            var start = 0;
            var inUrl = false;
            var inQuotes = false;
            for (var i = 0; i < header.Length; i++)
            {
                var c = header[i];
                if (c == '<' && !inQuotes)
                {
                    inUrl = true;
                }
                else if (c == '>' && !inQuotes)
                {
                    inUrl = false;
                }
                else if (c == '"' && !inUrl)
                {
                    inQuotes = !inQuotes;
                }
                else if (c == ',' && !inUrl && !inQuotes)
                {
                    yield return header[start..i].Trim();
                    start = i + 1;
                }
            }

            yield return header[start..].Trim();
        }
    }

    /// <summary>The table's columns: names, the JSON field each comes from, and the inferred types.</summary>
    private sealed class Columns
    {
        private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
        private readonly List<ColumnType> _types = [];

        private Columns()
        {
        }

        private enum ColumnType
        {
            BigInt,
            Double,
            Boolean,
            Varchar,
        }

        public List<WorkspaceColumn> Definitions { get; } = [];

        public int Count => Definitions.Count;

        public int? IndexOf(string key) => _byKey.TryGetValue(key, out var index) ? index : null;

        public static Columns From(List<JsonNode?> records)
        {
            var columns = new Columns();
            var keys = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sample = records.Take(SampleRecords).ToList();
            foreach (var record in sample)
            {
                var recordKeys = record is JsonObject obj ? obj.Select(p => p.Key) : ["value"];
                foreach (var key in recordKeys)
                {
                    if (keys.Count < MaxColumns && seen.Add(key))
                    {
                        keys.Add(key);
                    }
                }
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                var type = Infer(sample.Select(r => r is JsonObject o ? (o.TryGetPropertyValue(key, out var v) ? v : null) : key == "value" ? r : null));
                var baseName = ColumnName(key, i);
                var name = baseName;
                for (var n = 2; !names.Add(name); n++)
                {
                    name = string.Create(CultureInfo.InvariantCulture, $"{baseName}_{n}");
                }

                columns._byKey[key] = i;
                columns._types.Add(type);
                columns.Definitions.Add(new WorkspaceColumn(name, type switch
                {
                    ColumnType.BigInt => "BIGINT",
                    ColumnType.Double => "DOUBLE",
                    ColumnType.Boolean => "BOOLEAN",
                    _ => "VARCHAR",
                }));
            }

            return columns;
        }

        /// <summary>The value for column <paramref name="index"/>; null when it does not fit the column's type.</summary>
        public object? Convert(int index, JsonNode? node)
        {
            if (node is null)
            {
                return null;
            }

            var kind = node.GetValueKind();
            switch (_types[index])
            {
                case ColumnType.BigInt:
                    return kind == JsonValueKind.Number && node.AsValue().TryGetValue<long>(out var l) ? l : null;
                case ColumnType.Double:
                    return kind == JsonValueKind.Number && node.AsValue().TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;
                case ColumnType.Boolean:
                    return kind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null,
                    };
                default:
                    return kind switch
                    {
                        JsonValueKind.String => node.GetValue<string>(),
                        JsonValueKind.Null => null,
                        _ => node.ToJsonString(),
                    };
            }
        }

        private static ColumnType Infer(IEnumerable<JsonNode?> values)
        {
            bool ints = false, doubles = false, bools = false, other = false;
            foreach (var value in values)
            {
                if (value is null)
                {
                    continue;
                }

                switch (value.GetValueKind())
                {
                    case JsonValueKind.Null:
                        break;
                    case JsonValueKind.True or JsonValueKind.False:
                        bools = true;
                        break;
                    case JsonValueKind.Number:
                        if (value.AsValue().TryGetValue<long>(out var l))
                        {
                            if (l is > MaxSafeInteger or < -MaxSafeInteger)
                            {
                                other = true;
                            }
                            else
                            {
                                ints = true;
                            }
                        }
                        else if (value.AsValue().TryGetValue<double>(out var d) && double.IsFinite(d) && !IsBigInteger(value))
                        {
                            doubles = true;
                        }
                        else
                        {
                            other = true;
                        }

                        break;
                    default:
                        other = true;
                        break;
                }
            }

            if (other || (bools && (ints || doubles)))
            {
                return ColumnType.Varchar;
            }

            if (bools)
            {
                return ColumnType.Boolean;
            }

            if (doubles)
            {
                return ColumnType.Double;
            }

            return ints ? ColumnType.BigInt : ColumnType.Varchar;
        }

        /// <summary>An integer literal too large for <see cref="long"/> (no fraction or exponent).</summary>
        private static bool IsBigInteger(JsonNode value)
        {
            var text = value.ToJsonString();
            return !text.Contains('.', StringComparison.Ordinal) && !text.Contains('e', StringComparison.OrdinalIgnoreCase);
        }

        private static string ColumnName(string key, int index)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return string.Create(CultureInfo.InvariantCulture, $"column_{index + 1}");
            }

            var chars = key.Select(c => char.IsControl(c) ? '_' : c).ToArray();
            return new string(chars);
        }
    }
}
