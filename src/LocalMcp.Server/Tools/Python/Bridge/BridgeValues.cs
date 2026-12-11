using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>
/// Reading the fields of a bridge request and writing results, with the <c>localmcp</c>
/// module's names in the messages. Argument errors are <see cref="ErrorCode.Usage"/>, which the
/// script sees as <c>HostError</c> like any host error.
/// </summary>
/// <remarks>
/// Parameters on the wire: <c>null</c>, <c>true</c>/<c>false</c>, strings, JSON numbers (an
/// integer without fraction or exponent becomes a <see cref="long"/>, any other number a
/// <see cref="double"/>) and <c>{"decimal": "12.30"}</c> (a <see cref="decimal"/>). The module
/// turns dates, times, bytes and UUIDs into strings before sending them.
/// </remarks>
internal static class BridgeValues
{
    /// <summary>The most parameters a call accepts, as for run_js (PostgreSQL's own ceiling).</summary>
    public const int MaxParameters = 65_535;

    private const string DecimalTag = "decimal";

    /// <summary>Refuses fields the module never sends, so a mismatch shows at once.</summary>
    public static void AllowOnly(JsonObject request, string call, params string[] names)
    {
        foreach (var (name, _) in request)
        {
            if (name is not ("id" or "method") && Array.IndexOf(names, name) < 0)
            {
                throw Usage($"{call}: unexpected field '{Shorten(name)}' in the request.");
            }
        }
    }

    public static string RequiredString(JsonObject request, string field, string call)
    {
        if (request[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            throw Usage($"{call}: {Name(field)} must be a str.");
        }

        var text = value.GetValue<string>();
        return string.IsNullOrWhiteSpace(text) ? throw Usage($"{call}: {Name(field)} must not be empty.") : text;
    }

    /// <summary>A string, or null when the field is missing or null.</summary>
    public static string? OptionalString(JsonObject request, string field, string call) =>
        request[field] is null ? null : RequiredString(request, field, call);

    public static bool OptionalBool(JsonObject request, string field, string call) => request[field] switch
    {
        null => false,
        JsonValue v when v.GetValueKind() == JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => false,
        _ => throw Usage($"{call}: {field} must be True or False."),
    };

    /// <summary>The <c>params</c> field as the values the drivers bind: null, string, long, double, decimal or bool.</summary>
    public static IReadOnlyList<object?> Parameters(JsonObject request)
    {
        var node = request["params"];
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray array)
        {
            throw Usage("params must be a list or tuple of values, e.g. [1, 'a'].");
        }

        if (array.Count > MaxParameters)
        {
            throw Usage($"params has {array.Count} values; at most {MaxParameters} are allowed.");
        }

        var values = new object?[array.Count];
        for (var i = 0; i < array.Count; i++)
        {
            values[i] = Parameter(array[i], i);
        }

        return values;
    }

    /// <summary>A REST request for <c>api.get</c> (<paramref name="method"/> from the request) or <c>api.request</c>.</summary>
    public static ApiRequest ApiRequest(JsonObject request, string method, string path, string call, bool allowForm)
    {
        ApiBody? body = null;
        if (request["body"] is { } json)
        {
            body = new ApiBody { Json = json.DeepClone() };
        }

        if (allowForm && request["form"] is { } form)
        {
            if (body is not null)
            {
                throw Usage($"{call}: pass either body (sent as JSON) or form (sent as form fields), not both.");
            }

            body = new ApiBody { Form = Pairs(form, $"{call}: form") };
        }

        return new ApiRequest(method, path)
        {
            Query = request["query"] is { } query ? Pairs(query, $"{call}: query") : [],
            Headers = request["headers"] is { } headers ? Headers(headers, $"{call}: headers") : new Dictionary<string, string>(),
            Body = body,
        };
    }

    /// <summary>The <c>variables</c> of <c>api.graphql</c>: a dict, or null.</summary>
    public static JsonObject? Variables(JsonObject request, string call) => request["variables"] switch
    {
        null => null,
        JsonObject variables => (JsonObject)variables.DeepClone(),
        _ => throw Usage($"{call}: variables must be a dict."),
    };

    /// <summary>A host record in the result form (snake_case), as run_js's scripts see it.</summary>
    public static JsonNode? Record<T>(T value) => JsonSerializer.SerializeToNode(value, ResultJson.Options);

    /// <summary>An API response as <c>{status, headers, content_type, json, text, truncated}</c>; a repeated header is joined with ", ".</summary>
    public static JsonObject Response(ApiResponse response)
    {
        var headers = new JsonObject();
        foreach (var (name, value) in response.Headers)
        {
            headers[name] = headers[name] is JsonValue earlier ? $"{earlier.GetValue<string>()}, {value}" : value;
        }

        return new JsonObject
        {
            ["status"] = response.Status,
            ["headers"] = headers,
            ["content_type"] = response.ContentType,
            ["json"] = response.Json?.DeepClone(),
            ["text"] = response.Text,
            ["truncated"] = response.Truncated,
        };
    }

    /// <summary>A field's name as the script wrote the argument.</summary>
    private static string Name(string field) => field == "http_method" ? "method" : field;

    public static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);

    public static string Shorten(string text) => text.Length <= 64 ? text : string.Concat(text.AsSpan(0, 64), "...");

    private static object? Parameter(JsonNode? node, int index)
    {
        switch (node)
        {
            case null:
                return null;

            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.True:
                        return true;
                    case JsonValueKind.False:
                        return false;
                    case JsonValueKind.String:
                        return value.GetValue<string>();
                    case JsonValueKind.Number:
                        var text = value.ToJsonString();
                        if (text.AsSpan().IndexOfAny(".eE") < 0)
                        {
                            return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)
                                ? l
                                : throw Usage($"params[{index}] is an integer outside the 64-bit range; pass it as a str or a Decimal.");
                        }

                        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                            ? d
                            : throw Usage($"params[{index}] is outside the range of a float; pass it as a str or a Decimal.");
                    default:
                        throw Usage($"params[{index}] has an unsupported value.");
                }

            case JsonObject obj when obj.Count == 1 && obj[DecimalTag] is JsonValue tagged && tagged.GetValueKind() == JsonValueKind.String:
                return decimal.TryParse(tagged.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var m)
                    ? m
                    : throw Usage($"params[{index}] is a Decimal outside the range the app can bind (28 significant digits); pass it as a str.");

            case JsonArray:
                throw Usage($"params[{index}] is a list; each parameter must be None, bool, int, float, str, Decimal, datetime, date, time, bytes or UUID.");

            default:
                throw Usage($"params[{index}] is a dict; each parameter must be None, bool, int, float, str, Decimal, datetime, date, time, bytes or UUID.");
        }
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonNode node, string where)
    {
        if (node is not JsonObject obj)
        {
            throw Usage($"{where} must be a dict of names and values.");
        }

        var result = new List<KeyValuePair<string, string>>();
        foreach (var (name, value) in obj)
        {
            if (value is JsonArray array)
            {
                foreach (var item in array)
                {
                    if (Scalar(item, where) is { } text)
                    {
                        result.Add(new(name, text));
                    }
                }
            }
            else if (Scalar(value, where) is { } text)
            {
                result.Add(new(name, text));
            }
        }

        return result;
    }

    private static Dictionary<string, string> Headers(JsonNode node, string where)
    {
        if (node is not JsonObject obj)
        {
            throw Usage($"{where} must be a dict of header names and values.");
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in obj)
        {
            var text = value is JsonArray ? null : Scalar(value, where);
            if (text is null || !result.TryAdd(name, text))
            {
                throw Usage($"{where}: the header '{Shorten(name)}' needs one str value.");
            }
        }

        return result;
    }

    private static string? Scalar(JsonNode? node, string where) => node switch
    {
        null => null,
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        },
        _ => throw Usage($"{where}: values must be str, int, float or bool (or lists of them)."),
    };
}
