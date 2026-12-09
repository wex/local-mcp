using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MySqlConnector;

namespace LocalMcp.Core.Data.MySql;

/// <summary>
/// Type names and the MySQL-specific part of the SPEC 6 type mapping. Everything not handled
/// here (signed integers, DOUBLE, strings incl. ENUM/SET, YEAR, BLOBs, booleans) is left to
/// the pipeline's generic mapping.
/// </summary>
internal static class MySqlValues
{
    /// <summary>Largest integer a JSON number carries without precision loss (2^53).</summary>
    private const long MaxSafeInteger = 9_007_199_254_740_992;

    /// <summary>
    /// Upper-case engine type name. MySqlConnector reports unsigned integers with the signed
    /// name; the CLR type tells them apart, so they get an <c>UNSIGNED</c> suffix.
    /// </summary>
    public static string ColumnTypeName(string dataTypeName, Type fieldType)
    {
        var name = (dataTypeName ?? string.Empty).ToUpperInvariant();
        var unsigned = fieldType == typeof(byte) || fieldType == typeof(ushort) || fieldType == typeof(uint) || fieldType == typeof(ulong);
        return unsigned && name is "TINYINT" or "SMALLINT" or "MEDIUMINT" or "INT" or "BIGINT"
            ? name + " UNSIGNED"
            : name;
    }

    public static bool TryRead(DbDataReader reader, int ordinal, out JsonNode? value)
    {
        var typeName = reader.GetDataTypeName(ordinal);

        if (string.Equals(typeName, "JSON", StringComparison.OrdinalIgnoreCase))
        {
            value = ParseJson(reader.GetString(ordinal));
            return true;
        }

        if (reader.GetFieldType(ordinal) == typeof(decimal))
        {
            // DECIMAL(65,30) does not fit System.Decimal; MySqlDecimal keeps the server's text.
            value = JsonValue.Create(reader is MySqlDataReader mySql
                ? mySql.GetMySqlDecimal(ordinal).ToString()
                : reader.GetDecimal(ordinal).ToString(CultureInfo.InvariantCulture));
            return true;
        }

        var dateOnly = string.Equals(typeName, "DATE", StringComparison.OrdinalIgnoreCase);
        value = reader.GetValue(ordinal) switch
        {
            MySqlDateTime dt => JsonValue.Create(FormatDateTime(dt, dateOnly)),
            DateTime dt => JsonValue.Create(FormatDateTime(new MySqlDateTime(dt), dateOnly)),
            TimeSpan time => JsonValue.Create(FormatTime(time)),
            ulong u => Integer(u),
            uint u => JsonValue.Create((long)u),
            ushort u => JsonValue.Create((long)u),
            byte b => JsonValue.Create((long)b),
            sbyte b => JsonValue.Create((long)b),
            float f => JsonValue.Create(FloatToDouble(f)),
            ReadOnlyMemory<float> vector => FloatArray(vector.Span),
            float[] vector => FloatArray(vector),
            _ => null,
        };

        return value is not null;
    }

    /// <summary>A number within +/-2^53, otherwise a decimal string (SPEC 6).</summary>
    public static JsonNode Integer(ulong value) =>
        value <= MaxSafeInteger ? JsonValue.Create((long)value) : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Valid dates as RFC 3339 <c>full-date</c> or local date-time (MySQL DATETIME and
    /// TIMESTAMP carry no offset; TIMESTAMP is shown in the session time zone). Zero and
    /// partial dates such as <c>0000-00-00</c> keep MySQL's own text form.
    /// </summary>
    public static string FormatDateTime(MySqlDateTime value, bool dateOnly)
    {
        var inv = CultureInfo.InvariantCulture;
        var date = string.Create(inv, $"{value.Year:0000}-{value.Month:00}-{value.Day:00}");
        if (dateOnly)
        {
            return date;
        }

        var separator = value.IsValidDateTime ? "T" : " ";
        var time = string.Create(inv, $"{value.Hour:00}:{value.Minute:00}:{value.Second:00}");
        var fraction = value.Microsecond != 0 ? string.Create(inv, $".{value.Microsecond:000000}") : string.Empty;
        return date + separator + time + fraction;
    }

    /// <summary>
    /// MySQL TIME is a duration from -838:59:59 to 838:59:59, so it keeps MySQL's form
    /// <c>[-]HH:MM:SS[.ffffff]</c> with hours beyond 24 rather than a time of day.
    /// </summary>
    public static string FormatTime(TimeSpan value)
    {
        var inv = CultureInfo.InvariantCulture;
        var sign = value < TimeSpan.Zero ? "-" : string.Empty;
        var ticks = value.Ticks == long.MinValue ? long.MaxValue : Math.Abs(value.Ticks);
        var hours = ticks / TimeSpan.TicksPerHour;
        var minutes = ticks / TimeSpan.TicksPerMinute % 60;
        var seconds = ticks / TimeSpan.TicksPerSecond % 60;
        var micro = ticks % TimeSpan.TicksPerSecond / 10;
        var text = string.Create(inv, $"{sign}{hours:00}:{minutes:00}:{seconds:00}");
        return micro != 0 ? text + string.Create(inv, $".{micro:000000}") : text;
    }

    /// <summary>FLOAT widened without the binary noise (0.1f stays 0.1).</summary>
    public static double FloatToDouble(float value) =>
        double.Parse(value.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>JSON column text as embedded JSON; text that does not parse stays a string.</summary>
    public static JsonNode? ParseJson(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static JsonArray FloatArray(ReadOnlySpan<float> values)
    {
        var array = new JsonArray();
        foreach (var f in values)
        {
            array.Add(FloatToDouble(f));
        }

        return array;
    }
}
