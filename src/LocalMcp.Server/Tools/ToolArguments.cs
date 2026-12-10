using System.Globalization;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tools;

/// <summary>Validation and conversion of tool arguments shared by the database tools.</summary>
internal static class ToolArguments
{
    /// <summary>Longest string argument the activity log keeps whole (<c>ArgumentsJson</c>).</summary>
    internal const int MaxLoggedArgumentChars = 256;

    private const int MaxDecimalDigits = 28;

    /// <summary>Activity log JSON is shown to the user as text, not embedded in HTML: no escaping of non-ASCII or quotes.</summary>
    private static readonly JsonSerializerOptions LogJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Throws <see cref="ErrorCode.Usage"/> when a required string argument is missing or blank.</summary>
    public static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The argument '{name}' is required.");
        }

        return value;
    }

    /// <summary>Blank optional strings become null.</summary>
    public static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// Converts the <c>params</c> argument to the values <see cref="IDatabaseDriver.BindParameters"/>
    /// accepts: null, <see cref="string"/>, <see cref="long"/>, <see cref="decimal"/>,
    /// <see cref="double"/> or <see cref="bool"/>. Integers that fit in a long become long; other
    /// numbers become decimal when decimal holds them exactly, otherwise double. Arrays and
    /// objects are rejected with <see cref="ErrorCode.Usage"/>.
    /// </summary>
    public static IReadOnlyList<object?> ConvertParameters(IReadOnlyList<JsonElement>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return [];
        }

        var values = new object?[parameters.Count];
        for (var i = 0; i < parameters.Count; i++)
        {
            values[i] = ConvertScalar(parameters[i], i);
        }

        return values;
    }

    /// <summary>The parameters as a compact JSON array for the activity log and approval prompt; null when there are none.</summary>
    public static string? ParametersJson(IReadOnlyList<JsonElement>? parameters) =>
        parameters is null || parameters.Count == 0 ? null : JsonSerializer.Serialize(parameters);

    /// <summary>
    /// The call's arguments other than SQL, script source and parameters (table, schema, path,
    /// script name, ...) as a compact JSON object for the activity log
    /// (<see cref="ActivityEntry.ArgumentsJson"/>). Null values, blank strings and false flags are
    /// left out, strings longer than <see cref="MaxLoggedArgumentChars"/> are shortened, and the
    /// result is null when nothing is left.
    /// </summary>
    public static string? ArgumentsJson(params (string Name, object? Value)[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var json = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            JsonNode? node = value switch
            {
                null or false => null,
                string s when string.IsNullOrWhiteSpace(s) => null,
                string s => JsonValue.Create(ShortenForLog(s)),
                true => JsonValue.Create(true),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                _ => throw new ArgumentException($"Unsupported argument type {value.GetType().Name} for '{name}'.", nameof(arguments)),
            };
            if (node is not null)
            {
                json[name] = node;
            }
        }

        return ToLogJson(json);
    }

    /// <summary>
    /// Like the overload above, from the raw arguments of a
    /// call whose tool never ran (the SDK could not bind them): every argument except
    /// <paramref name="excluded"/>, with long strings shortened.
    /// </summary>
    public static string? ArgumentsJson(IDictionary<string, JsonElement>? arguments, params string[] excluded)
    {
        if (arguments is null)
        {
            return null;
        }

        var json = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            if (Array.IndexOf(excluded, name) >= 0 || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            json[ShortenForLog(name)] = value.ValueKind == JsonValueKind.String
                ? JsonValue.Create(ShortenForLog(value.GetString() ?? string.Empty))
                : RawForLog(value.GetRawText());
        }

        return ToLogJson(json);
    }

    private static string? ToLogJson(JsonObject json) => json.Count == 0 ? null : json.ToJsonString(LogJson);

    private static string ShortenForLog(string value) =>
        value.Length <= MaxLoggedArgumentChars ? value : string.Concat(value.AsSpan(0, MaxLoggedArgumentChars), "...");

    /// <summary>A non-string argument as JSON; one too long (or too deep) to keep is logged as a string with its start.</summary>
    private static JsonNode? RawForLog(string raw)
    {
        if (raw.Length <= MaxLoggedArgumentChars)
        {
            try
            {
                return JsonNode.Parse(raw);
            }
            catch (JsonException)
            {
                // Falls through to the text form.
            }
        }

        return JsonValue.Create(ShortenForLog(raw));
    }

    /// <summary>
    /// Maps the optional limit arguments to <see cref="RequestedLimits"/>; null when none is given.
    /// Each given value must be positive.
    /// </summary>
    public static RequestedLimits? Limits(int? maxRows = null, long? maxBytes = null, int? timeoutSeconds = null)
    {
        if (maxRows is null && maxBytes is null && timeoutSeconds is null)
        {
            return null;
        }

        RequirePositive(maxRows, "max_rows");
        RequirePositive(maxBytes, "max_bytes");
        RequirePositive(timeoutSeconds, "timeout_seconds");
        return new RequestedLimits(
            maxRows,
            maxBytes,
            timeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null);
    }

    private static void RequirePositive(long? value, string name)
    {
        if (value is <= 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The argument '{name}' must be a positive number.");
        }
    }

    private static object? ConvertScalar(JsonElement element, int index) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => ConvertNumber(element, index),
        _ => throw new LocalMcpException(
            ErrorCode.Usage,
            $"params[{index}] is {(element.ValueKind == JsonValueKind.Array ? "an array" : "an object")}; each parameter must be a string, number, boolean or null."),
    };

    private static object ConvertNumber(JsonElement element, int index)
    {
        if (element.TryGetInt64(out var l))
        {
            return l;
        }

        var raw = element.GetRawText();
        if (TryParseExact(raw, out var integral, out var isIntegral, out var fitsDecimal))
        {
            if (isIntegral && integral >= long.MinValue && integral <= long.MaxValue)
            {
                return (long)integral;
            }

            if (fitsDecimal)
            {
                return decimal.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }

        if (element.TryGetDouble(out var d) && double.IsFinite(d))
        {
            return d;
        }

        throw new LocalMcpException(ErrorCode.Usage, $"params[{index}] is a number out of range.");
    }

    /// <summary>
    /// Analyses a JSON number exactly: whether it is an integer (and its value), and whether
    /// <see cref="decimal"/> represents it without rounding (at most 28 significant digits and
    /// at most 28 digits after the point).
    /// </summary>
    private static bool TryParseExact(string raw, out BigInteger integral, out bool isIntegral, out bool fitsDecimal)
    {
        integral = BigInteger.Zero;
        isIntegral = false;
        fitsDecimal = false;

        var s = raw.AsSpan();
        var negative = s.Length > 0 && s[0] == '-';
        if (negative)
        {
            s = s[1..];
        }

        var exponent = 0;
        var e = s.IndexOfAny('e', 'E');
        if (e >= 0)
        {
            if (!int.TryParse(s[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            {
                return false;
            }

            s = s[..e];
        }

        var dot = s.IndexOf('.');
        var intPart = dot >= 0 ? s[..dot] : s;
        var fracPart = dot >= 0 ? s[(dot + 1)..] : [];
        var digits = string.Concat(intPart, fracPart).TrimStart('0');

        // value = digits * 10^-(scale)
        long scale = fracPart.Length - (long)exponent;
        if (digits.Length == 0)
        {
            isIntegral = true;
            fitsDecimal = true;
            return true;
        }

        var trimmed = digits.TrimEnd('0');
        scale -= digits.Length - trimmed.Length;
        digits = trimmed;

        if (scale <= 0)
        {
            // An integer: digits followed by -scale zeros.
            var totalDigits = digits.Length - scale;
            isIntegral = true;
            fitsDecimal = totalDigits <= MaxDecimalDigits;
            if (totalDigits <= 40)
            {
                integral = BigInteger.Parse(digits, CultureInfo.InvariantCulture) * BigInteger.Pow(10, (int)-scale);
                if (negative)
                {
                    integral = -integral;
                }
            }
            else
            {
                isIntegral = false; // far outside long; treat as a plain (double) number
            }

            return true;
        }

        fitsDecimal = digits.Length <= MaxDecimalDigits && scale <= MaxDecimalDigits;
        return true;
    }
}
