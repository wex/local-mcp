using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// Wire forms of statement parameters, script limits and API requests.
/// </summary>
/// <remarks>
/// Parameters keep their CLR type across the pipe (the types
/// <see cref="IDatabaseDriver.BindParameters"/> accepts): <c>null</c>, <c>true</c>/<c>false</c>
/// and strings as themselves; numbers as a one-property object with the value as an invariant
/// string, <c>{"long": "42"}</c>, <c>{"double": "1.5"}</c> (also <c>NaN</c>, <c>Infinity</c>,
/// <c>-Infinity</c>) or <c>{"decimal": "12.30"}</c>. A bare JSON number is a violation, so the
/// app never has to guess a type.
/// </remarks>
internal static class IpcValues
{
    private const string LongTag = "long";
    private const string DoubleTag = "double";
    private const string DecimalTag = "decimal";

    /// <summary>
    /// Encodes parameters. Integers of any CLR width become long (ulong above long's range
    /// becomes decimal), float becomes double. Any other type throws
    /// <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/>.
    /// </summary>
    public static JsonArray EncodeParameters(IReadOnlyList<object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var array = new JsonArray();
        for (var i = 0; i < parameters.Count; i++)
        {
            array.Add(EncodeParameter(parameters[i], i));
        }

        return array;
    }

    /// <summary>Decodes parameters written by <see cref="EncodeParameters"/>; anything else is an <see cref="IpcProtocolException"/>.</summary>
    public static IReadOnlyList<object?> DecodeParameters(JsonArray array)
    {
        ArgumentNullException.ThrowIfNull(array);
        var values = new object?[array.Count];
        for (var i = 0; i < array.Count; i++)
        {
            values[i] = DecodeParameter(array[i], i);
        }

        return values;
    }

    public static JsonObject EncodeLimits(ScriptLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return new JsonObject
        {
            ["timeout_ms"] = (long)limits.Timeout.TotalMilliseconds,
            ["max_memory_bytes"] = limits.MaxMemoryBytes,
            ["max_allocated_bytes"] = limits.MaxAllocatedBytes,
            ["max_recursion_depth"] = limits.MaxRecursionDepth,
            ["max_statements"] = limits.MaxStatements,
            ["max_console_bytes"] = limits.MaxConsoleBytes,
            ["max_output_bytes"] = limits.MaxOutputBytes,
        };
    }

    public static ScriptLimits DecodeLimits(JsonObject limits)
    {
        IpcMessage.AllowOnly(limits, "timeout_ms", "max_memory_bytes", "max_allocated_bytes", "max_recursion_depth", "max_statements", "max_console_bytes", "max_output_bytes");
        return new ScriptLimits
        {
            Timeout = TimeSpan.FromMilliseconds(Positive(limits, "timeout_ms")),
            MaxMemoryBytes = Positive(limits, "max_memory_bytes"),
            MaxAllocatedBytes = Positive(limits, "max_allocated_bytes"),
            MaxRecursionDepth = checked((int)Positive(limits, "max_recursion_depth")),
            MaxStatements = Positive(limits, "max_statements"),
            MaxConsoleBytes = checked((int)Positive(limits, "max_console_bytes")),
            MaxOutputBytes = checked((int)Positive(limits, "max_output_bytes")),
        };
    }

    /// <summary>Writes an API call's REST request into a <c>call</c> message (<see cref="IpcProtocol.ApiGet"/>, <see cref="IpcProtocol.ApiRequest"/>).</summary>
    public static void EncodeApiRequest(JsonObject message, string api, ApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(request);
        message["api"] = api;
        message["http_method"] = request.Method;
        message["path"] = request.Path;
        message["query"] = Pairs(request.Query);
        var headers = new JsonObject();
        foreach (var (name, value) in request.Headers)
        {
            headers[name] = value;
        }

        message["headers"] = headers;
        if (request.Body?.Json is { } json)
        {
            message["body"] = json.DeepClone();
        }
        else if (request.Body?.Form is { } form)
        {
            message["form"] = Pairs(form);
        }
    }

    /// <summary>Reads what <see cref="EncodeApiRequest"/> wrote; anything else is an <see cref="IpcProtocolException"/>.</summary>
    public static (string Api, ApiRequest Request) DecodeApiRequest(JsonObject message)
    {
        IpcMessage.AllowOnly(message, "id", "method", "api", "http_method", "path", "query", "headers", "body", "form");
        if (message.ContainsKey("body") && message.ContainsKey("form"))
        {
            throw new IpcProtocolException("An API call has both a body and a form.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (message.ContainsKey("headers"))
        {
            foreach (var (name, value) in IpcMessage.RequiredObject(message, "headers"))
            {
                var text = value is JsonValue v && v.GetValueKind() == JsonValueKind.String
                    ? v.GetValue<string>()
                    : throw new IpcProtocolException("A header value is not a string.");
                if (!headers.TryAdd(name, text))
                {
                    throw new IpcProtocolException("A header is given twice.");
                }
            }
        }

        ApiBody? body = null;
        if (message.ContainsKey("body"))
        {
            body = new ApiBody { Json = IpcMessage.Detach(message, "body") ?? throw new IpcProtocolException("The body is null.") };
        }
        else if (message.ContainsKey("form"))
        {
            body = new ApiBody { Form = ReadPairs(IpcMessage.OptionalArray(message, "form"), "form") };
        }

        var request = new ApiRequest(IpcMessage.RequiredString(message, "http_method"), IpcMessage.RequiredString(message, "path"))
        {
            Query = ReadPairs(IpcMessage.OptionalArray(message, "query"), "query"),
            Headers = headers,
            Body = body,
        };
        return (IpcMessage.RequiredString(message, "api"), request);
    }

    /// <summary>Writes a GraphQL request into a <c>call</c> message (<see cref="IpcProtocol.ApiGraphQl"/>).</summary>
    public static void EncodeGraphQl(JsonObject message, string api, GraphQlRequest request)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(request);
        message["api"] = api;
        message["query"] = request.Query;
        if (request.Variables is { } variables)
        {
            message["variables"] = variables.DeepClone();
        }

        if (request.OperationName is { } operation)
        {
            message["operation_name"] = operation;
        }
    }

    /// <summary>Reads what <see cref="EncodeGraphQl"/> wrote.</summary>
    public static (string Api, GraphQlRequest Request) DecodeGraphQl(JsonObject message)
    {
        IpcMessage.AllowOnly(message, "id", "method", "api", "query", "variables", "operation_name");
        var variables = message.ContainsKey("variables") ? IpcMessage.RequiredObject(message, "variables") : null;
        if (variables is not null)
        {
            message.Remove("variables");
        }

        var request = new GraphQlRequest(IpcMessage.RequiredString(message, "query"))
        {
            Variables = variables,
            OperationName = IpcMessage.OptionalString(message, "operation_name"),
        };
        return (IpcMessage.RequiredString(message, "api"), request);
    }

    private static JsonArray Pairs(IEnumerable<KeyValuePair<string, string>> pairs) =>
        new([.. pairs.Select(p => (JsonNode?)new JsonArray(JsonValue.Create(p.Key), JsonValue.Create(p.Value)))]);

    private static List<KeyValuePair<string, string>> ReadPairs(JsonArray array, string name)
    {
        var result = new List<KeyValuePair<string, string>>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonArray { Count: 2 } pair
                || pair[0] is not JsonValue k || k.GetValueKind() != JsonValueKind.String
                || pair[1] is not JsonValue v || v.GetValueKind() != JsonValueKind.String)
            {
                throw new IpcProtocolException($"An entry of '{name}' is not a pair of strings.");
            }

            result.Add(new(k.GetValue<string>(), v.GetValue<string>()));
        }

        return result;
    }

    private static long Positive(JsonObject limits, string name)
    {
        var value = IpcMessage.RequiredInteger(limits, name);
        return value > 0 ? value : throw new IpcProtocolException($"Limit '{name}' is not positive.");
    }

    private static JsonNode? EncodeParameter(object? value, int index) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        string s => JsonValue.Create(s),
        long l => Tagged(LongTag, l.ToString(CultureInfo.InvariantCulture)),
        int i => Tagged(LongTag, i.ToString(CultureInfo.InvariantCulture)),
        short s => Tagged(LongTag, s.ToString(CultureInfo.InvariantCulture)),
        sbyte s => Tagged(LongTag, s.ToString(CultureInfo.InvariantCulture)),
        byte b => Tagged(LongTag, b.ToString(CultureInfo.InvariantCulture)),
        ushort u => Tagged(LongTag, u.ToString(CultureInfo.InvariantCulture)),
        uint u => Tagged(LongTag, u.ToString(CultureInfo.InvariantCulture)),
        ulong u when u <= long.MaxValue => Tagged(LongTag, u.ToString(CultureInfo.InvariantCulture)),
        ulong u => Tagged(DecimalTag, u.ToString(CultureInfo.InvariantCulture)),
        double d => Tagged(DoubleTag, d.ToString("R", CultureInfo.InvariantCulture)),
        float f => Tagged(DoubleTag, ((double)f).ToString("R", CultureInfo.InvariantCulture)),
        decimal m => Tagged(DecimalTag, m.ToString(CultureInfo.InvariantCulture)),
        _ => throw new LocalMcpException(
            ErrorCode.Usage,
            $"Parameter {index + 1} is a {value.GetType().Name}; each parameter must be a string, number, boolean or null."),
    };

    private static JsonObject Tagged(string tag, string text) => new() { [tag] = text };

    private static object? DecodeParameter(JsonNode? node, int index)
    {
        switch (node)
        {
            case null:
                return null;

            case JsonValue value:
                return value.GetValueKind() switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => value.GetValue<string>(),
                    _ => throw new IpcProtocolException($"Parameter {index} is an untagged {value.GetValueKind()}."),
                };

            case JsonObject obj when obj.Count == 1:
                var (tag, inner) = obj.First();
                var text = inner is JsonValue v && v.GetValueKind() == JsonValueKind.String
                    ? v.GetValue<string>()
                    : throw new IpcProtocolException($"Parameter {index} has a non-string number.");
                return tag switch
                {
                    LongTag when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) => l,
                    DoubleTag when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
                    DecimalTag when decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var m) => m,
                    _ => throw new IpcProtocolException($"Parameter {index} is not a valid tagged number."),
                };

            default:
                throw new IpcProtocolException($"Parameter {index} has an unsupported shape.");
        }
    }
}
