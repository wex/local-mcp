using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Conversions for the <c>api</c> host object (PLAN 7g): a script's options object to an
/// <see cref="ApiRequest"/>, and an <see cref="ApiResponse"/> to a plain JS object
/// <c>{ status, headers, content_type, json, text, truncated }</c>. Options are read as
/// <c>JSON.stringify</c> sees them, so no CLR object reaches the script and none of its getters
/// run inside a host call.
/// </summary>
internal static class ApiValues
{
    /// <summary>
    /// A REST request from <c>options</c>: <c>query</c> (an object; an array value repeats the
    /// parameter), <c>headers</c> (an object of strings), <c>body</c> (any JSON value), and for
    /// <c>api.request</c> <c>form</c> (an object of fields); for <c>api.get</c> <c>method</c>
    /// (GET, HEAD or POST) and <c>body</c> for a read POST. Unknown option names are refused.
    /// </summary>
    public static ApiRequest Request(Jint.Engine engine, string method, string path, JsValue options, string call, bool allowMethod, bool allowForm)
    {
        var obj = Options(engine, options, call);
        string[] allowed = allowMethod ? ["query", "headers", "method", "body"] : allowForm ? ["query", "headers", "body", "form"] : ["query", "headers", "body"];
        foreach (var (name, _) in obj)
        {
            if (Array.IndexOf(allowed, name) < 0)
            {
                throw JsValues.Usage($"{call}: options has an unknown property '{Shorten(name)}'; the options are {string.Join(", ", allowed)}.");
            }
        }

        if (allowMethod && obj["method"] is { } m)
        {
            method = m is JsonValue v && v.GetValueKind() == JsonValueKind.String
                ? v.GetValue<string>()
                : throw JsValues.Usage($"{call}: options.method must be a string (GET, HEAD or POST).");
        }

        ApiBody? body = null;
        if (obj["body"] is { } json)
        {
            body = new ApiBody { Json = json.DeepClone() };
        }

        if (obj["form"] is { } form)
        {
            if (body is not null)
            {
                throw JsValues.Usage($"{call}: pass either options.body (sent as JSON) or options.form (sent as form fields), not both.");
            }

            body = new ApiBody { Form = Pairs(form, $"{call}: options.form") };
        }

        return new ApiRequest(method, path)
        {
            Query = obj["query"] is { } query ? Pairs(query, $"{call}: options.query") : [],
            Headers = obj["headers"] is { } headers ? Headers(headers, $"{call}: options.headers") : new Dictionary<string, string>(),
            Body = body,
        };
    }

    /// <summary>The <c>variables</c> of <c>api.graphql</c>: an object, or null for undefined and null.</summary>
    public static JsonObject? Variables(Jint.Engine engine, JsValue value)
    {
        if (value.IsUndefined() || value.IsNull())
        {
            return null;
        }

        return Options(engine, value, "api.graphql(api, query, variables, operationName): variables", "variables");
    }

    /// <summary>The response as a plain JS object.</summary>
    public static JsValue FromResponse(Jint.Engine engine, ApiResponse response)
    {
        var headers = new JsonObject();
        foreach (var (name, value) in response.Headers)
        {
            headers[name] = headers[name] is JsonValue earlier ? $"{earlier.GetValue<string>()}, {value}" : value;
        }

        var obj = new JsonObject
        {
            ["status"] = response.Status,
            ["headers"] = headers,
            ["content_type"] = response.ContentType,
            ["json"] = response.Json?.DeepClone(),
            ["text"] = response.Text,
            ["truncated"] = response.Truncated,
        };
        return JsValues.FromJson(engine, obj.ToJsonString());
    }

    private static JsonObject Options(Jint.Engine engine, JsValue value, string call, string what = "options")
    {
        if (value.IsUndefined() || value.IsNull())
        {
            return [];
        }

        if (!value.IsObject() || value.IsArray() || value is Jint.Native.Function.Function)
        {
            throw JsValues.Usage($"{call}: {what} must be an object.");
        }

        var json = JsValues.Stringify(engine, value) ?? "{}";
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? throw JsValues.Usage($"{call}: {what} must be an object.");
        }
        catch (JsonException)
        {
            throw JsValues.Usage($"{call}: {what} is nested more than 64 levels deep.");
        }
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonNode node, string where)
    {
        if (node is not JsonObject obj)
        {
            throw JsValues.Usage($"{where} must be an object of names and values.");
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
            throw JsValues.Usage($"{where} must be an object of header names and values.");
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in obj)
        {
            var text = value is JsonArray ? null : Scalar(value, where);
            if (text is null || !result.TryAdd(name, text))
            {
                throw JsValues.Usage($"{where}: the header '{Shorten(name)}' needs one string value.");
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
        _ => throw JsValues.Usage($"{where}: values must be strings, numbers or booleans (or arrays of them)."),
    };

    private static string Shorten(string text) => text.Length <= 64 ? text : string.Concat(text.AsSpan(0, 64), "...");
}
