using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Ipc;

/// <summary>
/// Wire forms of statement parameters and script limits.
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
