using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NpgsqlTypes;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>
/// Formatting of PostgreSQL values for the SPEC 6 result shape. Pure functions over CLR
/// values as Npgsql returns them, so they can be tested without a server.
/// </summary>
internal static class PostgresValues
{
    /// <summary>Largest integer a JSON number carries exactly (2^53).</summary>
    private const long MaxSafeInteger = 9_007_199_254_740_992;

    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 256 };

    /// <summary>
    /// Parses json/jsonb text into embedded JSON. Text that does not parse (deeper than the
    /// parser allows, for example) is returned as a JSON string instead of failing the row.
    /// A JSON <c>null</c> document yields a null node.
    /// </summary>
    public static JsonNode? ParseJson(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: JsonOptions);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    /// <summary>Exact decimal text, keeping the scale PostgreSQL sent (1.50 stays "1.50").</summary>
    public static string FormatDecimal(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Decodes PostgreSQL's binary numeric format into the text PostgreSQL itself prints:
    /// exact for any precision, <c>NaN</c>, <c>Infinity</c> and <c>-Infinity</c> included.
    /// Returns false when <paramref name="data"/> is not a well-formed binary numeric.
    /// </summary>
    /// <remarks>
    /// Layout: int16 ndigits, int16 weight, uint16 sign, uint16 dscale, then ndigits int16
    /// base-10000 digits; the first digit is multiplied by 10000^weight.
    /// </remarks>
    public static bool TryDecodeNumeric(ReadOnlySpan<byte> data, out string text)
    {
        text = string.Empty;
        if (data.Length < 8)
        {
            return false;
        }

        var ndigits = BinaryPrimitives.ReadInt16BigEndian(data);
        var weight = BinaryPrimitives.ReadInt16BigEndian(data[2..]);
        var sign = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        var dscale = BinaryPrimitives.ReadUInt16BigEndian(data[6..]);
        if (ndigits < 0 || data.Length != 8 + (2 * ndigits) || dscale > 0x3FFF)
        {
            return false;
        }

        switch (sign)
        {
            case 0xC000:
                text = "NaN";
                return ndigits == 0;
            case 0xD000:
                text = "Infinity";
                return ndigits == 0;
            case 0xF000:
                text = "-Infinity";
                return ndigits == 0;
            case 0x0000 or 0x4000:
                break;
            default:
                return false;
        }

        var digits = new short[ndigits];
        for (var i = 0; i < ndigits; i++)
        {
            digits[i] = BinaryPrimitives.ReadInt16BigEndian(data[(8 + (2 * i))..]);
            if (digits[i] is < 0 or > 9999)
            {
                return false;
            }
        }

        short DigitAt(int index) => index >= 0 && index < digits.Length ? digits[index] : (short)0;

        var sb = new StringBuilder();
        if (sign == 0x4000)
        {
            sb.Append('-');
        }

        if (weight < 0)
        {
            sb.Append('0');
        }
        else
        {
            for (var d = 0; d <= weight; d++)
            {
                sb.Append(DigitAt(d).ToString(d == 0 ? "D" : "D4", CultureInfo.InvariantCulture));
            }
        }

        if (dscale > 0)
        {
            var fraction = new StringBuilder();
            for (var d = weight + 1; fraction.Length < dscale; d++)
            {
                fraction.Append(DigitAt(d).ToString("D4", CultureInfo.InvariantCulture));
            }

            sb.Append('.').Append(fraction.ToString(0, dscale));
        }

        text = sb.ToString();
        return true;
    }

    /// <summary>
    /// Decodes PostgreSQL's binary array format whose elements are binary numerics into
    /// (nested) JSON arrays of numeric text. Returns null when <paramref name="data"/> is not
    /// such an array.
    /// </summary>
    /// <remarks>
    /// Layout: int32 ndim, int32 flags, uint32 element type, ndim × (int32 length, int32 lower
    /// bound), then each element as int32 length (-1 for NULL) and its bytes.
    /// </remarks>
    public static JsonArray? TryDecodeNumericArray(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            return null;
        }

        var ndim = BinaryPrimitives.ReadInt32BigEndian(data);
        if (ndim is < 0 or > 6 || data.Length < 12 + (8 * ndim))
        {
            return null;
        }

        var lengths = new int[ndim];
        for (var i = 0; i < ndim; i++)
        {
            lengths[i] = BinaryPrimitives.ReadInt32BigEndian(data[(12 + (8 * i))..]);
            if (lengths[i] < 0)
            {
                return null;
            }
        }

        var position = 12 + (8 * ndim);
        var elements = new List<JsonNode?>();
        var total = ndim == 0 ? 0 : lengths.Aggregate(1L, (a, b) => a * b);
        for (long i = 0; i < total; i++)
        {
            if (data.Length < position + 4)
            {
                return null;
            }

            var length = BinaryPrimitives.ReadInt32BigEndian(data[position..]);
            position += 4;
            if (length < 0)
            {
                elements.Add(null);
                continue;
            }

            if (data.Length < position + length || !TryDecodeNumeric(data.Slice(position, length), out var text))
            {
                return null;
            }

            elements.Add(JsonValue.Create(text));
            position += length;
        }

        if (position != data.Length)
        {
            return null;
        }

        var next = 0;
        return ndim == 0 ? [] : Nest(0);

        JsonArray Nest(int dimension)
        {
            var array = new JsonArray();
            for (var i = 0; i < lengths[dimension]; i++)
            {
                array.Add(dimension == ndim - 1 ? elements[next++] : Nest(dimension + 1));
            }

            return array;
        }
    }

    /// <summary>
    /// Text for a numeric value read as a double: NaN and the infinities in PostgreSQL's
    /// spelling, anything else round-trip formatted.
    /// </summary>
    public static string FormatNumericDouble(double value) => value switch
    {
        double.NaN => "NaN",
        double.PositiveInfinity => "Infinity",
        double.NegativeInfinity => "-Infinity",
        _ => value.ToString("R", CultureInfo.InvariantCulture),
    };

    /// <summary>timestamptz as RFC 3339 in UTC (<c>Z</c>); <c>infinity</c> and <c>-infinity</c> as PostgreSQL spells them.</summary>
    public static string FormatTimestampTz(DateTime value) => value == DateTime.MaxValue
        ? "infinity"
        : value == DateTime.MinValue
            ? "-infinity"
            : (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value)
                .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFF'Z'", CultureInfo.InvariantCulture);

    /// <summary>timestamp (without time zone) as an RFC 3339 date-time without an offset, because it has none.</summary>
    public static string FormatTimestamp(DateTime value) => value == DateTime.MaxValue
        ? "infinity"
        : value == DateTime.MinValue
            ? "-infinity"
            : value.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture);

    public static string FormatDate(DateTime value) => value == DateTime.MaxValue
        ? "infinity"
        : value == DateTime.MinValue
            ? "-infinity"
            : value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>time as <c>HH:mm:ss[.ffffff]</c>; PostgreSQL allows <c>24:00:00</c>.</summary>
    public static string FormatTime(TimeSpan value)
    {
        var hours = (int)Math.Floor(value.TotalHours);
        var text = string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{value.Minutes:00}:{value.Seconds:00}");
        return text + FormatFraction(value.Ticks % TimeSpan.TicksPerSecond);
    }

    /// <summary>timetz as <c>HH:mm:ss[.ffffff]+hh:mm</c>.</summary>
    public static string FormatTimeTz(DateTimeOffset value)
    {
        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return FormatTime(value.TimeOfDay)
            + string.Create(CultureInfo.InvariantCulture, $"{sign}{abs.Hours:00}:{abs.Minutes:00}");
    }

    /// <summary>
    /// interval as an ISO 8601 duration, the way PostgreSQL prints it with
    /// <c>IntervalStyle = iso_8601</c>: <c>P1Y2M3DT4H5M6.5S</c>, each part with its own sign,
    /// <c>PT0S</c> for zero.
    /// </summary>
    public static string FormatInterval(NpgsqlInterval value)
    {
        var sb = new StringBuilder("P");
        var years = value.Months / 12;
        var months = value.Months % 12;
        if (years != 0)
        {
            sb.Append(years.ToString(CultureInfo.InvariantCulture)).Append('Y');
        }

        if (months != 0)
        {
            sb.Append(months.ToString(CultureInfo.InvariantCulture)).Append('M');
        }

        if (value.Days != 0)
        {
            sb.Append(value.Days.ToString(CultureInfo.InvariantCulture)).Append('D');
        }

        // Time is in microseconds.
        var micros = value.Time;
        if (micros != 0)
        {
            sb.Append('T');
            var negative = micros < 0;
            var abs = negative ? -(BigInteger)micros : micros;
            var hours = abs / 3_600_000_000;
            var minutes = abs / 60_000_000 % 60;
            var seconds = abs / 1_000_000 % 60;
            var fraction = abs % 1_000_000;
            var sign = negative ? "-" : string.Empty;
            if (hours != 0)
            {
                sb.Append(sign).Append(hours.ToString(CultureInfo.InvariantCulture)).Append('H');
            }

            if (minutes != 0)
            {
                sb.Append(sign).Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('M');
            }

            if (seconds != 0 || fraction != 0)
            {
                sb.Append(sign).Append(seconds.ToString(CultureInfo.InvariantCulture));
                if (fraction != 0)
                {
                    sb.Append('.').Append(fraction.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0'));
                }

                sb.Append('S');
            }
        }

        return sb.Length == 1 ? "PT0S" : sb.ToString();
    }

    /// <summary>inet as PostgreSQL prints it: the address alone for a host (/32, /128), otherwise address/bits.</summary>
    public static string FormatInet(NpgsqlInet value)
    {
        var address = value.Address.ToString();
        var full = value.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        return value.Netmask == full
            ? address
            : address + "/" + value.Netmask.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>bit and bit varying as a string of 0 and 1, first bit first.</summary>
    public static string FormatBits(BitArray bits)
    {
        ArgumentNullException.ThrowIfNull(bits);
        var chars = new char[bits.Length];
        for (var i = 0; i < bits.Length; i++)
        {
            chars[i] = bits[i] ? '1' : '0';
        }

        return new string(chars);
    }

    /// <summary>macaddr and macaddr8 the way PostgreSQL prints them: lower-case hex pairs separated by colons.</summary>
    public static string FormatMacAddress(PhysicalAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return string.Join(':', address.GetAddressBytes().Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Maps a CLR value Npgsql returned (an array element, a record field, or a scalar the
    /// driver handles itself) with the SPEC 6 rules. <paramref name="typeName"/> is the
    /// PostgreSQL internal type name of the value, when known; it decides how date and time
    /// values and json strings are written.
    /// </summary>
    public static JsonNode? MapClrValue(object? value, string? typeName)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case string s:
                return typeName is "json" or "jsonb" ? ParseJson(s) : JsonValue.Create(s);
            case char c:
                return JsonValue.Create(c.ToString());
            case bool b:
                return JsonValue.Create(b);
            case byte or sbyte or short or ushort or int or uint:
                return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            case long l:
                return l is >= -MaxSafeInteger and <= MaxSafeInteger
                    ? JsonValue.Create(l)
                    : JsonValue.Create(l.ToString(CultureInfo.InvariantCulture));
            case ulong ul:
                return ul <= MaxSafeInteger
                    ? JsonValue.Create(ul)
                    : JsonValue.Create(ul.ToString(CultureInfo.InvariantCulture));
            case BigInteger bi:
                return JsonValue.Create(bi.ToString(CultureInfo.InvariantCulture));
            case double d when typeName == "numeric":
                return JsonValue.Create(FormatNumericDouble(d));
            case float f:
                return MapDouble(f);
            case double d:
                return MapDouble(d);
            case decimal m:
                return JsonValue.Create(FormatDecimal(m));
            case byte[] bytes:
                return JsonValue.Create(Convert.ToBase64String(bytes));
            case DateTime dt:
                return JsonValue.Create(typeName switch
                {
                    "date" => FormatDate(dt),
                    "timestamp" => FormatTimestamp(dt),
                    "timestamptz" => FormatTimestampTz(dt),
                    _ when dt.Kind == DateTimeKind.Utc => FormatTimestampTz(dt),
                    _ => FormatTimestamp(dt),
                });
            case DateOnly date:
                return JsonValue.Create(date == DateOnly.MaxValue ? "infinity" : date == DateOnly.MinValue ? "-infinity" : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            case TimeOnly time:
                return JsonValue.Create(FormatTime(time.ToTimeSpan()));
            case DateTimeOffset dto:
                return JsonValue.Create(typeName == "timetz"
                    ? FormatTimeTz(dto)
                    : dto.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFzzz", CultureInfo.InvariantCulture));
            case TimeSpan ts:
                return JsonValue.Create(typeName == "interval"
                    ? FormatInterval(new NpgsqlInterval(0, ts.Days, (ts.Ticks - (ts.Days * TimeSpan.TicksPerDay)) / 10))
                    : FormatTime(ts));
            case NpgsqlInterval interval:
                return JsonValue.Create(FormatInterval(interval));
            case Guid g:
                return JsonValue.Create(g.ToString("D"));
            case IPAddress ip:
                return JsonValue.Create(ip.ToString());
            case PhysicalAddress mac:
                return JsonValue.Create(FormatMacAddress(mac));
            case BitArray bits:
                return JsonValue.Create(FormatBits(bits));
            case IDictionary<string, string?> dict:
            {
                var obj = new JsonObject();
                foreach (var (k, v) in dict)
                {
                    obj[k] = v is null ? null : JsonValue.Create(v);
                }

                return obj;
            }

            case Array array:
                return MapArray(array, typeName);
            default:
                return JsonValue.Create(InvariantToString(value));
        }
    }

    /// <summary>
    /// A CLR array (any rank) as nested JSON arrays. Elements are mapped with
    /// <see cref="MapClrValue"/> using <paramref name="elementTypeName"/>.
    /// </summary>
    public static JsonArray MapArray(Array array, string? elementTypeName)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (array.Rank == 1)
        {
            var result = new JsonArray();
            foreach (var item in array)
            {
                result.Add(MapClrValue(item, elementTypeName));
            }

            return result;
        }

        var indices = new int[array.Rank];
        return MapDimension(array, 0, indices, elementTypeName);
    }

    private static JsonArray MapDimension(Array array, int dimension, int[] indices, string? elementTypeName)
    {
        var result = new JsonArray();
        var lower = array.GetLowerBound(dimension);
        var upper = array.GetUpperBound(dimension);
        for (var i = lower; i <= upper; i++)
        {
            indices[dimension] = i;
            result.Add(dimension == array.Rank - 1
                ? MapClrValue(array.GetValue(indices), elementTypeName)
                : MapDimension(array, dimension + 1, indices, elementTypeName));
        }

        return result;
    }

    private static JsonValue MapDouble(double d) => double.IsFinite(d)
        ? JsonValue.Create(d)
        : JsonValue.Create(FormatNumericDouble(d));

    private static string FormatFraction(long ticks)
    {
        if (ticks == 0)
        {
            return string.Empty;
        }

        // Ticks are 100 ns; PostgreSQL has microseconds.
        var micros = ticks / 10;
        return micros == 0
            ? string.Empty
            : "." + micros.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0');
    }

    /// <summary>
    /// <see cref="object.ToString"/> under the invariant culture. Some Npgsql types (ranges,
    /// geometric types) format their numbers with the current culture, which would turn
    /// 1.5 into "1,5" on a Finnish desktop.
    /// </summary>
    public static string InvariantToString(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        }

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            return value.ToString() ?? string.Empty;
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
