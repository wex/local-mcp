using System.Globalization;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;
using DuckDB.NET.Native;

namespace LocalMcp.Core.Workspace.Excel;

/// <summary>How a DuckDB column is written to an Excel cell (PLAN 7i).</summary>
internal enum XlsxCellKind
{
    /// <summary>Integers: a number within ±2^53, otherwise text, so no digit is lost.</summary>
    Integer,

    /// <summary>FLOAT and DOUBLE: a number; NaN and the infinities as text.</summary>
    Floating,

    /// <summary>DECIMAL: a number with at most 15 significant digits (all Excel keeps), otherwise the exact text.</summary>
    Decimal,

    Boolean,

    /// <summary>DATE: a serial date with a date format.</summary>
    Date,

    /// <summary>TIMESTAMP (any precision) and TIMESTAMPTZ (in UTC): a serial date with a date-time format.</summary>
    DateTime,

    /// <summary>VARCHAR: text.</summary>
    Varchar,

    /// <summary>Everything else (TIME, UUID, BLOB as base64, INTERVAL, LIST, STRUCT, MAP, JSON...): text, nested values as JSON.</summary>
    Other,
}

/// <summary>Reads DuckDB values and writes them as Excel cells (WP 11E).</summary>
/// <remarks>
/// Dates before 1900-01-01 (Excel's first day) and infinite dates are written as ISO text.
/// Excel counts a 29 February 1900 that never was, so serials from 1 March 1900 on are the OLE
/// dates and earlier ones one less, matching <see cref="XlsxWorkbook.FromSerial"/>.
/// </remarks>
internal static class XlsxExportValues
{
    /// <summary>2^53: integers up to it in magnitude survive Excel's doubles.</summary>
    private const long MaxExactInteger = 9_007_199_254_740_992;

    /// <summary>Excel keeps 15 significant digits of a number.</summary>
    private const int MaxSignificantDigits = 15;

    private static readonly DateTime OleEpoch = new(1899, 12, 30, 0, 0, 0, DateTimeKind.Unspecified);
    private static readonly DateTime FirstExcelDay = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
    private static readonly JsonSerializerOptions ReadableJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static XlsxCellKind KindOf(DuckDBType type) => type switch
    {
        DuckDBType.TinyInt or DuckDBType.SmallInt or DuckDBType.Integer or DuckDBType.BigInt or DuckDBType.HugeInt
            or DuckDBType.UnsignedTinyInt or DuckDBType.UnsignedSmallInt or DuckDBType.UnsignedInteger or DuckDBType.UnsignedBigInt or DuckDBType.UnsignedHugeInt => XlsxCellKind.Integer,
        DuckDBType.Float or DuckDBType.Double => XlsxCellKind.Floating,
        DuckDBType.Decimal => XlsxCellKind.Decimal,
        DuckDBType.Boolean => XlsxCellKind.Boolean,
        DuckDBType.Date => XlsxCellKind.Date,
        DuckDBType.Timestamp or DuckDBType.TimestampS or DuckDBType.TimestampMs or DuckDBType.TimestampNs or DuckDBType.TimestampTz => XlsxCellKind.DateTime,
        DuckDBType.Varchar => XlsxCellKind.Varchar,
        _ => XlsxCellKind.Other,
    };

    public static XlsxColumnFormat FormatOf(XlsxCellKind kind) => kind switch
    {
        XlsxCellKind.Date => XlsxColumnFormat.Date,
        XlsxCellKind.DateTime => XlsxColumnFormat.DateTime,
        _ => XlsxColumnFormat.General,
    };

    /// <summary>Writes the value at <paramref name="ordinal"/> to column <paramref name="ordinal"/>; NULL writes no cell.</summary>
    public static void Write(DuckDBDataReader reader, int ordinal, DuckDBType type, XlsxCellKind kind, XlsxSheetWriter sheet)
    {
        if (reader.IsDBNull(ordinal))
        {
            return;
        }

        switch (kind)
        {
            case XlsxCellKind.Varchar:
                sheet.WriteText(ordinal, reader.GetString(ordinal));
                break;
            case XlsxCellKind.Boolean:
                sheet.WriteBoolean(ordinal, reader.GetBoolean(ordinal));
                break;
            case XlsxCellKind.Floating:
                WriteFloating(reader, ordinal, type, sheet);
                break;
            case XlsxCellKind.Integer:
                WriteInteger(reader, ordinal, type, sheet);
                break;
            case XlsxCellKind.Decimal:
                WriteDecimal(Render(DuckDbValues.Read(reader, ordinal, type)), ordinal, sheet);
                break;
            case XlsxCellKind.Date or XlsxCellKind.DateTime:
                WriteDate(reader, ordinal, type, sheet);
                break;
            default:
                sheet.WriteText(ordinal, Render(DuckDbValues.Read(reader, ordinal, type)));
                break;
        }
    }

    /// <summary>The Excel serial of <paramref name="value"/> (1900 date system), or null before 1900-01-01.</summary>
    internal static double? ToSerial(DateTime value)
    {
        if (value < FirstExcelDay)
        {
            return null;
        }

        // Exact to the tick, unlike DateTime.ToOADate, which stops at milliseconds.
        var days = (value.Ticks - OleEpoch.Ticks) / (double)TimeSpan.TicksPerDay;
        return days < 61 ? days - 1 : days;
    }

    /// <summary>
    /// The number of significant digits of an exact decimal text (<c>-0.00120</c> has 2):
    /// digits without leading zeros and without trailing zeros of the fraction or the integer.
    /// </summary>
    internal static int SignificantDigits(string exact)
    {
        var digits = exact.AsSpan().TrimStart('-').TrimStart('+');
        Span<char> buffer = digits.Length <= 256 ? stackalloc char[digits.Length] : new char[digits.Length];
        var length = 0;
        foreach (var c in digits)
        {
            if (char.IsAsciiDigit(c))
            {
                buffer[length++] = c;
            }
        }

        var significant = buffer[..length].TrimStart('0').TrimEnd('0');
        return significant.Length;
    }

    /// <summary>A JSON value as cell text: strings as they are, anything else (nested values) as compact JSON.</summary>
    internal static string Render(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(ReadableJson),
    };

    private static void WriteFloating(DuckDBDataReader reader, int ordinal, DuckDBType type, XlsxSheetWriter sheet)
    {
        if (type == DuckDBType.Float)
        {
            var single = reader.GetFloat(ordinal);
            WriteFinite(float.IsFinite(single), single.ToString("R", CultureInfo.InvariantCulture), single, ordinal, sheet);
            return;
        }

        var value = reader.GetDouble(ordinal);
        WriteFinite(double.IsFinite(value), value.ToString("R", CultureInfo.InvariantCulture), value, ordinal, sheet);
    }

    private static void WriteFinite(bool finite, string text, double value, int ordinal, XlsxSheetWriter sheet)
    {
        if (finite)
        {
            sheet.WriteNumber(ordinal, text);
        }
        else
        {
            sheet.WriteText(ordinal, double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
        }
    }

    private static void WriteInteger(DuckDBDataReader reader, int ordinal, DuckDBType type, XlsxSheetWriter sheet)
    {
        BigInteger value;
        try
        {
            value = reader.GetValue(ordinal) switch
            {
                sbyte n => n,
                byte n => n,
                short n => n,
                ushort n => n,
                int n => n,
                uint n => n,
                long n => n,
                ulong n => n,
                Int128 n => (BigInteger)n,
                UInt128 n => (BigInteger)n,
                BigInteger n => n,
                var other => BigInteger.Parse(Convert.ToString(other, CultureInfo.InvariantCulture)!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
            };
        }
        catch (Exception e) when (e is InvalidCastException or OverflowException or FormatException or NotSupportedException)
        {
            sheet.WriteText(ordinal, Render(DuckDbValues.Read(reader, ordinal, type)));
            return;
        }

        var text = value.ToString(CultureInfo.InvariantCulture);
        if (BigInteger.Abs(value) <= MaxExactInteger)
        {
            sheet.WriteNumber(ordinal, text);
        }
        else
        {
            sheet.WriteText(ordinal, text);
        }
    }

    private static void WriteDecimal(string exact, int ordinal, XlsxSheetWriter sheet)
    {
        if (SignificantDigits(exact) <= MaxSignificantDigits)
        {
            sheet.WriteNumber(ordinal, exact);
        }
        else
        {
            sheet.WriteText(ordinal, exact);
        }
    }

    private static void WriteDate(DuckDBDataReader reader, int ordinal, DuckDBType type, XlsxSheetWriter sheet)
    {
        DateTime? value;
        try
        {
            value = reader.GetValue(ordinal) switch
            {
                // TIMESTAMPTZ arrives as a DateTime of kind Unspecified that is really UTC (DuckDbValues).
                DateTime dateTime => DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified),
                DateOnly date => date.ToDateTime(TimeOnly.MinValue),
                DateTimeOffset offset => offset.UtcDateTime,
                _ => null,
            };
        }
        catch (Exception e) when (e is OverflowException or InvalidCastException or ArgumentOutOfRangeException or InvalidOperationException or NotSupportedException)
        {
            // Infinite dates and timestamps beyond year 9999.
            value = null;
        }

        if (value is not { } known)
        {
            sheet.WriteText(ordinal, Render(DuckDbValues.Read(reader, ordinal, type)));
        }
        else if (ToSerial(known) is { } serial)
        {
            sheet.WriteDate(ordinal, serial);
        }
        else if (type == DuckDBType.Date)
        {
            sheet.WriteText(ordinal, known.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        else
        {
            sheet.WriteText(ordinal, Render(DuckDbValues.Read(reader, ordinal, type)));
        }
    }
}
