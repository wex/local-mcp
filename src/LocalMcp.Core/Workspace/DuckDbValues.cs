using System.Collections;
using System.Data;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using DuckDB.NET.Native;
using LocalMcp.Core.Data;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// The SPEC 6 type mapping for DuckDB results, on top of the generic <see cref="ValueMapper"/>.
/// </summary>
/// <remarks>
/// DuckDB.NET quirks handled here: TIMESTAMPTZ arrives as a <see cref="DateTime"/> of kind
/// Unspecified that is really UTC; DECIMAL values beyond <see cref="decimal"/> and infinite
/// timestamps throw on <c>GetValue</c>; intervals with months do not convert to
/// <see cref="TimeSpan"/>; BLOBs arrive as streams. JSON columns arrive as text (DuckDB.NET does
/// not expose the JSON alias), so they are returned as strings.
/// </remarks>
internal static class DuckDbValues
{
    /// <summary>The DuckDB SQL type name of a result column, upper case, e.g. <c>DECIMAL(18,4)</c>, <c>TIMESTAMP WITH TIME ZONE</c>.</summary>
    public static string TypeName(DuckDBType type, DataRow? schemaRow) => type switch
    {
        DuckDBType.Boolean => "BOOLEAN",
        DuckDBType.TinyInt => "TINYINT",
        DuckDBType.SmallInt => "SMALLINT",
        DuckDBType.Integer => "INTEGER",
        DuckDBType.BigInt => "BIGINT",
        DuckDBType.UnsignedTinyInt => "UTINYINT",
        DuckDBType.UnsignedSmallInt => "USMALLINT",
        DuckDBType.UnsignedInteger => "UINTEGER",
        DuckDBType.UnsignedBigInt => "UBIGINT",
        DuckDBType.HugeInt => "HUGEINT",
        DuckDBType.UnsignedHugeInt => "UHUGEINT",
        DuckDBType.Float => "FLOAT",
        DuckDBType.Double => "DOUBLE",
        DuckDBType.Decimal => DecimalName(schemaRow),
        DuckDBType.Varchar => "VARCHAR",
        DuckDBType.Blob => "BLOB",
        DuckDBType.Uuid => "UUID",
        DuckDBType.Date => "DATE",
        DuckDBType.Time => "TIME",
        DuckDBType.TimeTz => "TIME WITH TIME ZONE",
        DuckDBType.Timestamp => "TIMESTAMP",
        DuckDBType.TimestampS => "TIMESTAMP_S",
        DuckDBType.TimestampMs => "TIMESTAMP_MS",
        DuckDBType.TimestampNs => "TIMESTAMP_NS",
        DuckDBType.TimestampTz => "TIMESTAMP WITH TIME ZONE",
        DuckDBType.Interval => "INTERVAL",
        DuckDBType.Enum => "ENUM",
        DuckDBType.List => "LIST",
        DuckDBType.Array => "ARRAY",
        DuckDBType.Struct => "STRUCT",
        DuckDBType.Map => "MAP",
        DuckDBType.Union => "UNION",
        DuckDBType.Bit => "BIT",
        DuckDBType.VarInt => "VARINT",
        DuckDBType.SqlNull => "NULL",
        _ => type.ToString().ToUpperInvariant(),
    };

    public static DuckDBType ParseType(string dataTypeName) =>
        Enum.TryParse<DuckDBType>(dataTypeName, ignoreCase: true, out var type) ? type : DuckDBType.Invalid;

    /// <summary>Reads one non-null value as JSON.</summary>
    public static JsonNode? Read(DuckDBDataReader reader, int ordinal, DuckDBType type)
    {
        if (type is DuckDBType.Decimal or DuckDBType.Interval)
        {
            // GetValue rounds DECIMAL(29..38) values to System.Decimal's 28-29 digits without an
            // error, and turns an interval's microseconds into days; the provider-specific value
            // is exact.
            return MapProviderSpecific(reader.GetProviderSpecificValue(ordinal));
        }

        object value;
        try
        {
            value = reader.GetValue(ordinal);
        }
        catch (Exception e) when (e is OverflowException or InvalidCastException or ArgumentOutOfRangeException or InvalidOperationException or NotSupportedException)
        {
            // Wide decimals, infinite timestamps, intervals with months: the provider-specific
            // value still carries them.
            return MapProviderSpecific(reader.GetProviderSpecificValue(ordinal));
        }

        return type switch
        {
            DuckDBType.TimestampTz when value is DateTime utc => JsonValue.Create(ValueMapper.FormatDateTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc))),
            DuckDBType.TimeTz when value is DateTimeOffset time => JsonValue.Create(FormatTimeTz(time)),
            _ => Map(value),
        };
    }

    /// <summary>ISO 8601 duration as PostgreSQL prints it (<c>P1Y2M3DT4H5M6.5S</c>, <c>PT0S</c>), like the PostgreSQL driver.</summary>
    public static string FormatInterval(int months, int days, long micros)
    {
        var sb = new StringBuilder("P");
        var inv = CultureInfo.InvariantCulture;
        if (months / 12 != 0)
        {
            sb.Append((months / 12).ToString(inv)).Append('Y');
        }

        if (months % 12 != 0)
        {
            sb.Append((months % 12).ToString(inv)).Append('M');
        }

        if (days != 0)
        {
            sb.Append(days.ToString(inv)).Append('D');
        }

        var hours = micros / 3_600_000_000;
        var minutes = micros / 60_000_000 % 60;
        var seconds = micros % 60_000_000;
        if (hours != 0 || minutes != 0 || seconds != 0)
        {
            sb.Append('T');
            if (hours != 0)
            {
                sb.Append(hours.ToString(inv)).Append('H');
            }

            if (minutes != 0)
            {
                sb.Append(minutes.ToString(inv)).Append('M');
            }

            if (seconds != 0)
            {
                sb.Append(FormatScaled(seconds, 6, trimFraction: true)).Append('S');
            }
        }

        return sb.Length == 1 ? "PT0S" : sb.ToString();
    }

    /// <summary>
    /// <paramref name="unscaled"/> / 10^<paramref name="scale"/> as exact text. DECIMAL values keep
    /// all <paramref name="scale"/> digits (<c>1.50</c>), as the other drivers print them.
    /// </summary>
    public static string FormatScaled(BigInteger unscaled, int scale, bool trimFraction = false)
    {
        var negative = unscaled.Sign < 0;
        var digits = BigInteger.Abs(unscaled).ToString(CultureInfo.InvariantCulture);
        if (scale > 0)
        {
            digits = digits.PadLeft(scale + 1, '0');
            var integer = digits[..^scale];
            var fraction = trimFraction ? digits[^scale..].TrimEnd('0') : digits[^scale..];
            digits = fraction.Length == 0 ? integer : integer + "." + fraction;
        }

        return negative ? "-" + digits : digits;
    }

    private static string DecimalName(DataRow? row)
    {
        if (row is not null
            && row.Table.Columns.Contains("NumericPrecision")
            && row["NumericPrecision"] is not DBNull and var precision
            && row["NumericScale"] is not DBNull and var scale)
        {
            return string.Create(CultureInfo.InvariantCulture, $"DECIMAL({Convert.ToInt32(precision, CultureInfo.InvariantCulture)},{Convert.ToInt32(scale, CultureInfo.InvariantCulture)})");
        }

        return "DECIMAL";
    }

    private static JsonNode? MapProviderSpecific(object? value) => value switch
    {
        DuckDBDecimal d => JsonValue.Create(FormatScaled(d.Value.ToBigInteger(), d.Scale)),
        DuckDBTimestamp t when t.IsPositiveInfinity => JsonValue.Create("infinity"),
        DuckDBTimestamp t when t.IsNegativeInfinity => JsonValue.Create("-infinity"),
        DuckDBDateOnly d when d.IsPositiveInfinity => JsonValue.Create("infinity"),
        DuckDBDateOnly d when d.IsNegativeInfinity => JsonValue.Create("-infinity"),
        DuckDBInterval i => JsonValue.Create(FormatInterval(i.Months, i.Days, (long)i.Micros)),
        _ => Map(value),
    };

    /// <summary>Nested values (LIST, STRUCT, MAP) recursively; scalars by <see cref="ValueMapper"/>.</summary>
    private static JsonNode? Map(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case Stream stream:
                using (var copy = new MemoryStream())
                {
                    stream.CopyTo(copy);
                    return JsonValue.Create(Convert.ToBase64String(copy.GetBuffer(), 0, (int)copy.Length));
                }

            case DuckDBInterval or DuckDBDecimal or DuckDBTimestamp or DuckDBDateOnly:
                return MapProviderSpecific(value);
            case string or byte[]:
                return ValueMapper.Map(value);
            case IDictionary dictionary:
                var obj = new JsonObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    obj[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = Map(entry.Value);
                }

                return obj;
            case IEnumerable items:
                var array = new JsonArray();
                foreach (var item in items)
                {
                    array.Add(Map(item));
                }

                return array;
            default:
                return ValueMapper.Map(value);
        }
    }

    private static string FormatTimeTz(DateTimeOffset value) =>
        value.ToString("HH:mm:ss.FFFFFFzzz", CultureInfo.InvariantCulture);
}
