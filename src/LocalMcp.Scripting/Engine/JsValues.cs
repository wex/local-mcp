using System.Text;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Native.Error;
using Jint.Native.Array;
using Jint.Native.Json;
using Jint.Native.Object;
using Jint.Runtime.Descriptors;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Conversions between host values and plain JavaScript values. Nothing here hands a CLR
/// object to the script: results are serialised to JSON and parsed into ordinary JS objects.
/// </summary>
internal static class JsValues
{
    /// <summary>The most parameters a call accepts (PostgreSQL's own ceiling); also bounds the C# loop over a script array.</summary>
    public const int MaxParameters = 65_535;

    private const double MaxSafeInteger = 9_007_199_254_740_991d;

    private static readonly HashSet<string> WireCodes =
        Enum.GetValues<ErrorCode>().Select(c => c.ToWire()).ToHashSet(StringComparer.Ordinal);

    /// <summary>A JSON document (from the host, already SPEC 6 values) as plain JS values.</summary>
    public static JsValue FromJson(Jint.Engine engine, string json) => new JsonParser(engine).Parse(json);

    /// <summary>Any host record, serialised with the result options (snake_case), as plain JS values.</summary>
    public static JsValue FromRecord<T>(Jint.Engine engine, T value) =>
        FromJson(engine, System.Text.Json.JsonSerializer.Serialize(value, ResultJson.Options));

    /// <summary>
    /// The rows of a query as a JS array of row objects. The array also carries two
    /// non-enumerable properties, <c>columns</c> (<c>[{name, type}]</c>) and <c>truncated</c>,
    /// which <c>JSON.stringify</c> and <c>for...of</c> ignore.
    /// </summary>
    public static JsValue FromQueryResult(Jint.Engine engine, QueryResult result)
    {
        var rows = FromJson(engine, System.Text.Json.JsonSerializer.Serialize(result.Rows, ResultJson.Options));
        var array = (ObjectInstance)rows;
        array.DefineOwnProperty("columns", new PropertyDescriptor(FromRecord(engine, result.Columns), PropertyFlag.None));
        array.DefineOwnProperty("truncated", new PropertyDescriptor(result.Truncated ? JsBoolean.True : JsBoolean.False, PropertyFlag.None));
        return array;
    }

    /// <summary>
    /// The JSON text of <paramref name="value"/> as <c>JSON.stringify</c> makes it, or null when it
    /// has none (undefined, a function, a symbol). Throws the script's own TypeError for cycles and BigInt.
    /// </summary>
    public static string? Stringify(Jint.Engine engine, JsValue value) =>
        new Jint.Native.Json.JsonSerializer(engine).Serialize(value) is JsString s ? s.ToString() : null;

    /// <summary>
    /// The <c>params</c> argument of a host call as the values
    /// <see cref="IDatabaseDriver.BindParameters"/> accepts: null, string, long, double or bool.
    /// Integers within +/-2^53 become long; other finite numbers double; BigInt long when it fits.
    /// </summary>
    public static IReadOnlyList<object?> ToParameters(JsValue value)
    {
        if (value.IsUndefined() || value.IsNull())
        {
            return [];
        }

        if (value is not ArrayInstance array)
        {
            throw Usage("params must be an array of values, e.g. [1, 'a'].");
        }

        var length = array.Get("length").AsNumber();
        if (length > MaxParameters)
        {
            throw Usage($"params has {length} values; at most {MaxParameters} are allowed.");
        }

        var result = new object?[(int)length];
        for (var i = 0; i < length; i++)
        {
            result[i] = ToParameter(array.Get(i), i);
        }

        return result;
    }

    /// <summary>A required string argument; anything else is a USAGE error.</summary>
    public static string RequiredString(JsValue value, string name)
    {
        if (!value.IsString())
        {
            throw Usage($"{name} must be a string.");
        }

        var s = value.AsString();
        if (string.IsNullOrWhiteSpace(s))
        {
            throw Usage($"{name} must not be empty.");
        }

        return s;
    }

    /// <summary>An optional string argument: undefined and null become null.</summary>
    public static string? OptionalString(JsValue value, string name)
    {
        if (value.IsUndefined() || value.IsNull())
        {
            return null;
        }

        return RequiredString(value, name);
    }

    /// <summary>
    /// "Name: message" of a thrown value, read without running any script: only an
    /// <see cref="ErrorInstance"/>'s own data properties (and its prototypes' data properties
    /// for <c>name</c>) are read. A host error (one with a wire <c>code</c>) reads "CODE: message".
    /// Returns null for anything else, so the caller falls back to Jint's own message.
    /// </summary>
    public static string? DescribeError(JsValue thrown)
    {
        if (thrown is not ErrorInstance error)
        {
            return null;
        }

        var message = DataString(error, "message") ?? string.Empty;
        var code = DataString(error, "code");
        if (code is not null && WireCodes.Contains(code))
        {
            return $"{code}: {message}";
        }

        // A proxy's traps are script, so the walk stops at the first one.
        ObjectInstance? current = error;
        for (var hops = 0; current is not null && !IsProxy(current) && hops < 16; hops++)
        {
            if (DataString(current, "name") is { } name)
            {
                return message.Length == 0 ? name : $"{name}: {message}";
            }

            current = current.Prototype;
        }

        return message.Length == 0 ? null : message;
    }

    /// <summary>Text for one <c>console.log</c> argument.</summary>
    public static string ConsoleText(Jint.Engine engine, JsValue value)
    {
        if (value.IsString())
        {
            return value.AsString();
        }

        if (value.IsUndefined())
        {
            return "undefined";
        }

        if (value.IsSymbol())
        {
            return value.ToString();
        }

        if (value is ErrorInstance error)
        {
            return DescribeError(error) ?? "Error";
        }

        if (value.IsObject())
        {
            if (value is Jint.Native.Function.Function)
            {
                return "[Function]";
            }

            return Stringify(engine, value) ?? "undefined";
        }

        // null, booleans, numbers, BigInt.
        return Jint.Runtime.TypeConverter.ToString(value);
    }

    /// <summary>UTF-8 size of <paramref name="text"/>.</summary>
    public static int Utf8Length(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>The longest prefix of <paramref name="text"/> whose UTF-8 form fits <paramref name="maxBytes"/>, never splitting a surrogate pair.</summary>
    public static string Utf8Prefix(string text, int maxBytes)
    {
        var bytes = 0;
        var i = 0;
        while (i < text.Length)
        {
            var width = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(i, width));
            if (bytes + size > maxBytes)
            {
                break;
            }

            bytes += size;
            i += width;
        }

        return text[..i];
    }

    public static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);

    private static object? ToParameter(JsValue value, int index)
    {
        if (value.IsUndefined() || value.IsNull())
        {
            return null;
        }

        if (value.IsString())
        {
            return value.AsString();
        }

        if (value.IsBoolean())
        {
            return value.AsBoolean();
        }

        if (value.IsNumber())
        {
            var d = value.AsNumber();
            if (!double.IsFinite(d))
            {
                throw Usage($"params[{index}] is {(double.IsNaN(d) ? "NaN" : d > 0 ? "Infinity" : "-Infinity")}; pass a finite number, a string or null.");
            }

            if (Math.Abs(d) <= MaxSafeInteger && Math.Floor(d) == d)
            {
                return (long)d;
            }

            return d;
        }

        if (value.IsBigInt())
        {
            var big = Jint.Runtime.TypeConverter.ToBigInt(value);
            if (big >= long.MinValue && big <= long.MaxValue)
            {
                return (long)big;
            }

            throw Usage($"params[{index}] is a BigInt out of the 64-bit range; pass it as a string.");
        }

        if (value.IsDate())
        {
            throw Usage($"params[{index}] is a Date; pass a string such as date.toISOString().");
        }

        var kind = value.IsArray() ? "an array" : value.IsSymbol() ? "a symbol" : value is Jint.Native.Function.Function ? "a function" : "an object";
        throw Usage($"params[{index}] is {kind}; each parameter must be a string, number, boolean or null.");
    }

    private static string? DataString(ObjectInstance obj, string key)
    {
        var descriptor = obj.GetOwnProperty(key);
        if (descriptor == PropertyDescriptor.Undefined || descriptor.IsAccessorDescriptor())
        {
            return null;
        }

        return descriptor.Value is JsString s ? s.ToString() : null;
    }

    private static bool IsProxy(ObjectInstance obj) => obj.GetType().Name.Contains("Proxy", StringComparison.Ordinal);
}
