using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;

namespace LocalMcp.Server.Tools.Apis;

/// <summary>Validation and conversion of the API tools' arguments, and the shape of their results.</summary>
internal static class ApiArguments
{
    /// <summary>The request headers every agent may set (PLAN 7g); a source can allow more.</summary>
    public static readonly IReadOnlyList<string> SafeRequestHeaders = ["Accept", "Accept-Language", "If-None-Match"];

    /// <summary>JSON nested deeper than this is returned as text, so the result itself can always be serialised.</summary>
    internal const int MaxStructuredDepth = 40;

    private const int MaxHeaderValueLength = 8192;

    private static readonly JsonSerializerOptions LogJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The <c>query</c> argument: an object whose values are strings, numbers or booleans, or
    /// arrays of them (the parameter is repeated). Null values are left out.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Query(JsonElement? query) => Pairs(query, "query");

    /// <summary>The <c>headers</c> argument: an object of header names to strings (numbers and booleans as text).</summary>
    public static IReadOnlyDictionary<string, string> Headers(JsonElement? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return result;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The argument 'headers' must be an object of header names and values, for example {\"Accept\": \"application/json\"}.");
        }

        foreach (var property in element.EnumerateObject())
        {
            var value = Scalar(property.Value, $"headers.{property.Name}")
                ?? throw new LocalMcpException(ErrorCode.Usage, $"The header '{ApiAccess.Shorten(property.Name, 60)}' has no value.");
            if (!result.TryAdd(property.Name, value))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The header '{ApiAccess.Shorten(property.Name, 60)}' is given twice.");
            }
        }

        return result;
    }

    /// <summary>
    /// The request body: <paramref name="body"/> as JSON, or <paramref name="form"/> (an object of
    /// fields) as form fields; not both. Null when neither is given.
    /// </summary>
    public static ApiBody? Body(JsonElement? body, JsonElement? form)
    {
        var hasBody = body is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
        var hasForm = form is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
        if (hasBody && hasForm)
        {
            throw new LocalMcpException(ErrorCode.Usage, "Pass either 'body' (sent as JSON) or 'form' (sent as form fields), not both.");
        }

        if (hasBody)
        {
            return new ApiBody { Json = JsonNode.Parse(body!.Value.GetRawText()) };
        }

        return hasForm ? new ApiBody { Form = Pairs(form, "form") } : null;
    }

    /// <summary>
    /// A body for the approval prompt and the activity log: the JSON body, or the form fields as
    /// an object (a repeated field as an array); null without a body.
    /// </summary>
    public static string? BodyJson(ApiBody? body)
    {
        if (body?.Json is { } json)
        {
            return json.ToJsonString();
        }

        if (body?.Form is not { } form)
        {
            return null;
        }

        var obj = new JsonObject();
        foreach (var group in form.GroupBy(p => p.Key, StringComparer.Ordinal))
        {
            var values = group.Select(p => p.Value).ToList();
            obj[group.Key] = values.Count == 1 ? JsonValue.Create(values[0]) : new JsonArray([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);
        }

        return obj.ToJsonString();
    }

    /// <summary>The agent's headers in a canonical form, for the key of a remote write's identical retry; null without headers.</summary>
    public static string? HeadersKey(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        var obj = new JsonObject();
        foreach (var (name, value) in headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            obj[name.ToLowerInvariant()] = value;
        }

        return CanonicalJson.Of(obj.ToJsonString());
    }

    /// <summary>
    /// The agent's headers as the API client will check them (only the safe set and the names the
    /// source allows, single-line values), before a write is shown to the user.
    /// </summary>
    public static void CheckHeaders(ApiSource source, IReadOnlyDictionary<string, string>? headers)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            var allowed = SafeRequestHeaders.Concat(source.AllowedRequestHeaders).ToList();
            if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The header '{ApiAccess.Shorten(name, 60)}' is not allowed for the API '{source.Name}'. Allowed: {string.Join(", ", allowed)}.");
            }

            if (value.Length > MaxHeaderValueLength || value.Any(char.IsControl))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The value of the header '{name}' has a line break or control character, or is too long.");
            }
        }
    }

    /// <summary>A JSON argument (a body, variables) as compact JSON for the activity log; null when not given.</summary>
    public static string? CompactJson(JsonElement? value) =>
        value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } given ? JsonNode.Parse(given.GetRawText())?.ToJsonString() : null;

    /// <summary>The parameters an activity entry shows for a request: its body, or null.</summary>
    public static string? LogBody(ApiBody? body) => BodyJson(body);

    /// <summary>
    /// The tool's other arguments for the activity log, as <c>ToolArguments.ArgumentsJson</c> makes them, with JSON arguments (query, headers, paginate) kept as JSON when short.
    /// </summary>
    public static string? LogArguments(params (string Name, object? Value)[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var plain = arguments.Where(a => a.Value is not JsonElement).ToArray();
        var json = ToolArguments.ArgumentsJson(plain) is { } text ? JsonNode.Parse(text)!.AsObject() : [];
        foreach (var (name, value) in arguments)
        {
            if (value is JsonElement { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } element
                && !(element.ValueKind == JsonValueKind.Object && !element.EnumerateObject().Any()))
            {
                json[name] = Shortened(element);
            }
        }

        return json.Count == 0 ? null : json.ToJsonString(LogJson);
    }

    /// <summary>The <c>variables</c> argument: an object, or null.</summary>
    public static JsonObject? Variables(JsonElement? variables)
    {
        if (variables is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The argument 'variables' must be an object of variable names and values.");
        }

        return JsonNode.Parse(element.GetRawText())!.AsObject();
    }

    private static JsonNode Shortened(JsonElement element)
    {
        var raw = element.GetRawText();
        return raw.Length <= ToolArguments.MaxLoggedArgumentChars ? JsonNode.Parse(raw)! : JsonValue.Create(string.Concat(raw.AsSpan(0, ToolArguments.MaxLoggedArgumentChars), "..."));
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonElement? argument, string name)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (argument is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return result;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The argument '{name}' must be an object of names and values, for example {{\"status\": \"open\", \"limit\": 50}}.");
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                {
                    if (Scalar(item, $"{name}.{property.Name}") is { } value)
                    {
                        result.Add(new(property.Name, value));
                    }
                }
            }
            else if (Scalar(property.Value, $"{name}.{property.Name}") is { } value)
            {
                result.Add(new(property.Name, value));
            }
        }

        return result;
    }

    private static string? Scalar(JsonElement value, string where) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new LocalMcpException(ErrorCode.Usage, $"'{ApiAccess.Shorten(where, 80)}' must be a string, number or boolean{(where.StartsWith("headers.", StringComparison.Ordinal) ? string.Empty : " (or an array of them)")}."),
    };

    /// <summary>How deep <paramref name="node"/> nests.</summary>
    internal static int Depth(JsonNode? node, int limit)
    {
        var deepest = 0;
        var stack = new Stack<(JsonNode? Node, int Depth)>();
        stack.Push((node, 1));
        while (stack.Count > 0)
        {
            var (current, depth) = stack.Pop();
            if (depth > deepest)
            {
                deepest = depth;
                if (deepest > limit)
                {
                    return deepest;
                }
            }

            switch (current)
            {
                case JsonObject obj:
                    foreach (var (_, child) in obj)
                    {
                        stack.Push((child, depth + 1));
                    }

                    break;
                case JsonArray array:
                    foreach (var child in array)
                    {
                        stack.Push((child, depth + 1));
                    }

                    break;
            }
        }

        return deepest;
    }

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// What <c>api_get</c>, <c>api_request</c> and <c>graphql</c> return: the status (a non-2xx status
/// is a result, not an error), the selected response headers, the media type, the body as
/// <c>json</c> or <c>text</c>, whether it was cut at the byte cap, its size and the time taken.
/// </summary>
internal sealed record ApiResponseOutput(
    int Status,
    IReadOnlyDictionary<string, string> Headers,
    string? ContentType,
    JsonNode? Json,
    string? Text,
    bool Truncated,
    long Bytes,
    long ElapsedMs,
    string? Note)
{
    public static ApiResponseOutput From(ApiResponse response, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(response);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in response.Headers)
        {
            headers[name] = headers.TryGetValue(name, out var earlier) ? $"{earlier}, {value}" : value;
        }

        var json = response.Json;
        var text = response.Text;
        string? note = null;
        if (json is not null && ApiArguments.Depth(json, ApiArguments.MaxStructuredDepth) > ApiArguments.MaxStructuredDepth)
        {
            text = json.ToJsonString();
            json = null;
            note = $"The JSON body nests more than {ApiArguments.MaxStructuredDepth} levels deep, so it is returned as text.";
        }

        if (response.Truncated)
        {
            note = $"The body is larger than the byte limit of this call ({ApiArguments.Invariant(maxBytes)} bytes), so it is not parsed and 'text' holds its start. Ask the API for less (filters, fewer fields, a smaller page), or load many records into the workspace with workspace_load and 'api'.";
        }

        return new ApiResponseOutput(response.Status, headers, response.ContentType, json, text, response.Truncated, response.Bytes, response.ElapsedMs, note);
    }
}
