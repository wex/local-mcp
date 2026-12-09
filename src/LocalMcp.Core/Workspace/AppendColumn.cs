using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Data;

namespace LocalMcp.Core.Workspace;

/// <summary>How a column is written by the appender.</summary>
internal enum AppendKind
{
    Boolean,
    TinyInt,
    SmallInt,
    Integer,
    BigInt,
    UTinyInt,
    USmallInt,
    UInteger,
    UBigInt,
    HugeInt,
    UHugeInt,
    Float,
    Double,
    Decimal,
    Text,
    Blob,
    Uuid,
    Date,
    Time,
    Timestamp,
    TimestampTz,

    /// <summary>
    /// The appender cannot write the type exactly (DECIMAL wider than <see cref="decimal"/>,
    /// INTERVAL with months, TIME WITH TIME ZONE, nested types, ...): the column is appended as
    /// VARCHAR and converted with one <c>ALTER ... USING CAST</c> when the writer completes.
    /// </summary>
    Staged,
}

/// <summary>A writer column: its declared DuckDB type and how values reach it.</summary>
internal sealed partial class AppendColumn
{
    /// <summary>Largest DECIMAL precision whose every value fits <see cref="decimal"/>.</summary>
    private const int MaxDirectDecimalPrecision = 28;

    private static readonly string[] TimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd",
    ];

    private static readonly string[] TimeFormats = ["HH:mm:ss.FFFFFFF", "HH:mm"];

    private AppendColumn(string name, string type, AppendKind kind, int precision, int scale)
    {
        Name = name;
        Type = type;
        Kind = kind;
        Precision = precision;
        Scale = scale;
    }

    public string Name { get; }

    /// <summary>Declared type, upper case, as the table finally has it.</summary>
    public string Type { get; }

    public AppendKind Kind { get; }

    /// <summary>Type the staging table is created with.</summary>
    public string StagingType => Kind == AppendKind.Staged ? "VARCHAR" : Type;

    public int Precision { get; }

    public int Scale { get; }

    /// <summary>Validates a <see cref="WorkspaceColumn"/>; a type that could inject SQL fails with <see cref="ErrorCode.Usage"/>.</summary>
    public static AppendColumn From(WorkspaceColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (string.IsNullOrEmpty(column.Name))
        {
            throw new LocalMcpException(ErrorCode.Usage, "Every column needs a name.");
        }

        var type = (column.DuckDbType ?? string.Empty).Trim().ToUpperInvariant();
        type = WhiteSpace().Replace(type, " ");
        if (!SafeType().IsMatch(type))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"Column '{column.Name}' has an unsupported type '{column.DuckDbType}'.");
        }

        var match = DecimalType().Match(type);
        if (match.Success)
        {
            var precision = match.Groups["p"].Success ? int.Parse(match.Groups["p"].Value, CultureInfo.InvariantCulture) : 18;
            var scale = match.Groups["s"].Success ? int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) : (match.Groups["p"].Success ? 0 : 3);
            if (precision is < 1 or > 38 || scale < 0 || scale > precision)
            {
                throw new LocalMcpException(ErrorCode.Usage, $"Column '{column.Name}' has an invalid DECIMAL precision or scale.");
            }

            var declared = string.Create(CultureInfo.InvariantCulture, $"DECIMAL({precision},{scale})");
            return new AppendColumn(column.Name, declared, precision <= MaxDirectDecimalPrecision ? AppendKind.Decimal : AppendKind.Staged, precision, scale);
        }

        var kind = type switch
        {
            "BOOLEAN" or "BOOL" or "LOGICAL" => AppendKind.Boolean,
            "TINYINT" or "INT1" => AppendKind.TinyInt,
            "SMALLINT" or "INT2" or "SHORT" => AppendKind.SmallInt,
            "INTEGER" or "INT" or "INT4" or "SIGNED" => AppendKind.Integer,
            "BIGINT" or "INT8" or "LONG" => AppendKind.BigInt,
            "UTINYINT" => AppendKind.UTinyInt,
            "USMALLINT" => AppendKind.USmallInt,
            "UINTEGER" => AppendKind.UInteger,
            "UBIGINT" => AppendKind.UBigInt,
            "HUGEINT" or "INT128" => AppendKind.HugeInt,
            "UHUGEINT" or "UINT128" => AppendKind.UHugeInt,
            "FLOAT" or "FLOAT4" or "REAL" => AppendKind.Float,
            "DOUBLE" or "FLOAT8" => AppendKind.Double,
            "VARCHAR" or "TEXT" or "STRING" or "CHAR" or "BPCHAR" or "JSON" => AppendKind.Text,
            "BLOB" or "BYTEA" or "BINARY" or "VARBINARY" => AppendKind.Blob,
            "UUID" => AppendKind.Uuid,
            "DATE" => AppendKind.Date,
            "TIME" => AppendKind.Time,
            "TIMESTAMP" or "DATETIME" => AppendKind.Timestamp,
            "TIMESTAMPTZ" or "TIMESTAMP WITH TIME ZONE" => AppendKind.TimestampTz,
            _ => AppendKind.Staged,
        };

        return new AppendColumn(column.Name, type, kind, 0, 0);
    }

    /// <summary>
    /// Converts one contract value (see <see cref="IWorkspaceTableWriter.AppendRow"/>, strings
    /// included) to the exact CLR type the appender writes for this column. Throws
    /// <see cref="FormatException"/>, <see cref="OverflowException"/> or
    /// <see cref="InvalidCastException"/> when the value cannot be stored without loss.
    /// </summary>
    public object? Convert(object? value)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        return Kind switch
        {
            AppendKind.Boolean => ToBoolean(value),
            AppendKind.TinyInt => checked((sbyte)ToInteger(value)),
            AppendKind.SmallInt => checked((short)ToInteger(value)),
            AppendKind.Integer => checked((int)ToInteger(value)),
            AppendKind.BigInt => checked((long)ToInteger(value)),
            AppendKind.UTinyInt => checked((byte)ToInteger(value)),
            AppendKind.USmallInt => checked((ushort)ToInteger(value)),
            AppendKind.UInteger => checked((uint)ToInteger(value)),
            AppendKind.UBigInt => checked((ulong)ToInteger(value)),
            AppendKind.HugeInt => CheckRange(ToInteger(value), Int128.MinValue, Int128.MaxValue),
            AppendKind.UHugeInt => CheckRange(ToInteger(value), UInt128.MinValue, UInt128.MaxValue),
            AppendKind.Float => (float)ToDouble(value),
            AppendKind.Double => ToDouble(value),
            AppendKind.Decimal => ToDecimal(value),
            AppendKind.Text or AppendKind.Staged => ToText(value),
            AppendKind.Blob => value switch
            {
                byte[] bytes => bytes,
                ReadOnlyMemory<byte> memory => memory.ToArray(),
                _ => throw new InvalidCastException("only binary values fit a BLOB column"),
            },
            AppendKind.Uuid => value switch
            {
                Guid g => g,
                string s => Guid.Parse(s, CultureInfo.InvariantCulture),
                byte[] { Length: 16 } bytes => new Guid(bytes),
                _ => throw new InvalidCastException("not a UUID"),
            },
            AppendKind.Date => value switch
            {
                DateOnly d => d,
                DateTime dt when dt.TimeOfDay == TimeSpan.Zero => DateOnly.FromDateTime(dt),
                string s => DateOnly.ParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                _ => throw new InvalidCastException("not a date"),
            },
            AppendKind.Time => value switch
            {
                TimeOnly t => t,
                TimeSpan ts when ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1) => TimeOnly.FromTimeSpan(ts),
                string s => TimeOnly.ParseExact(s.Trim(), TimeFormats, CultureInfo.InvariantCulture),
                _ => throw new InvalidCastException("not a time of day"),
            },
            AppendKind.Timestamp => ToTimestamp(value),
            AppendKind.TimestampTz => ToTimestampTz(value),
            _ => throw new InvalidOperationException("Unknown column kind."),
        };
    }

    private static bool ToBoolean(object value) => value switch
    {
        bool b => b,
        string s when bool.TryParse(s.Trim(), out var b) => b,
        sbyte or byte or short or ushort or int or uint or long or ulong => ToInteger(value) switch
        {
            var n when n == BigInteger.Zero => false,
            var n when n == BigInteger.One => true,
            _ => throw new InvalidCastException("only 0 and 1 are booleans"),
        },
        _ => throw new InvalidCastException("not a boolean"),
    };

    private static BigInteger ToInteger(object value) => value switch
    {
        sbyte n => n,
        byte n => n,
        short n => n,
        ushort n => n,
        int n => n,
        uint n => n,
        long n => n,
        ulong n => n,
        Int128 n => n,
        UInt128 n => n,
        BigInteger n => n,
        decimal d when d == decimal.Truncate(d) => new BigInteger(d),
        double d when double.IsFinite(d) && d == Math.Truncate(d) => new BigInteger(d),
        float f when float.IsFinite(f) && f == MathF.Truncate(f) => new BigInteger(f),
        string s => BigInteger.Parse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
        decimal or double or float => throw new InvalidCastException("the value has a fraction"),
        _ => throw new InvalidCastException("not an integer"),
    };

    private static BigInteger CheckRange<T>(BigInteger value, T min, T max)
        where T : IBinaryInteger<T>
    {
        if (value < BigInteger.CreateTruncating(min) || value > BigInteger.CreateTruncating(max))
        {
            throw new OverflowException("the value is out of range");
        }

        return value;
    }

    private static double ToDouble(object value) => value switch
    {
        double d => d,
        float f => double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        decimal d => (double)d,
        string s => s.Trim() switch
        {
            "NaN" => double.NaN,
            "Infinity" or "inf" => double.PositiveInfinity,
            "-Infinity" or "-inf" => double.NegativeInfinity,
            var t => double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture),
        },
        _ => (double)ToInteger(value),
    };

    private decimal ToDecimal(object value)
    {
        var d = value switch
        {
            decimal m => m,
            string s => decimal.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture),

            // Shortest round-trip text, so a REAL 12.34 stays 12.34 rather than 12.339999999999999857891452847979962825775146484375.
            double x when double.IsFinite(x) => decimal.Parse(x.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
            float f when float.IsFinite(f) => decimal.Parse(f.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
            double or float => throw new InvalidCastException("NaN and infinity are not decimals"),
            _ => (decimal)ToInteger(value),
        };

        // Like DuckDB's own cast: round to the column's scale, then check the integer digits.
        var rounded = Math.Round(d, Scale, MidpointRounding.AwayFromZero);
        var limit = Pow10(Precision - Scale);
        if (Math.Abs(decimal.Truncate(rounded)) >= limit)
        {
            throw new OverflowException(string.Create(CultureInfo.InvariantCulture, $"the value does not fit DECIMAL({Precision},{Scale})"));
        }

        return rounded;
    }

    private static decimal Pow10(int exponent)
    {
        var result = 1m;
        for (var i = 0; i < exponent; i++)
        {
            result *= 10m;
        }

        return result;
    }

    private static DateTime ToTimestamp(object value) => value switch
    {
        DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Unspecified),

        // As DuckDB casts TIMESTAMPTZ to TIMESTAMP (in UTC): the instant, as UTC wall-clock time.
        DateTimeOffset dto => DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Unspecified),
        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
        string s => ParseTimestamp(s),
        _ => throw new InvalidCastException("not a timestamp"),
    };

    private static DateTime ParseTimestamp(string text)
    {
        var s = text.Trim();
        if (DateTime.TryParseExact(s, TimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return local;
        }

        return DateTime.SpecifyKind(ParseOffset(s).UtcDateTime, DateTimeKind.Unspecified);
    }

    private static DateTimeOffset ToTimestampTz(object value) => value switch
    {
        DateTimeOffset dto => dto,
        DateTime { Kind: DateTimeKind.Local } dt => new DateTimeOffset(dt),

        // Utc or Unspecified: the value is taken as UTC, which is how drivers return instants.
        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
        string s => ParseOffset(s.Trim()),
        _ => throw new InvalidCastException("not a timestamp"),
    };

    private static DateTimeOffset ParseOffset(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string ToText(object value) => value switch
    {
        string s => s,
        bool b => b ? "true" : "false",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        DateTime dt => ValueMapper.FormatDateTime(dt),
        DateTimeOffset dto => ValueMapper.FormatDateTimeOffset(dto),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),

        // DuckDB's interval syntax; casts to INTERVAL and reads well as text.
        TimeSpan ts => string.Create(CultureInfo.InvariantCulture, $"{ts.Ticks / 10} microseconds"),
        Guid g => g.ToString("D"),
        byte[] bytes => System.Convert.ToBase64String(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    [GeneratedRegex(@"^(DECIMAL|NUMERIC)(\s*\(\s*(?<p>\d{1,3})\s*(,\s*(?<s>\d{1,3})\s*)?\))?$")]
    private static partial Regex DecimalType();

    /// <summary>Type names the writer accepts: words, an optional (n[,m]) and array brackets. Nothing that could end the CREATE TABLE.</summary>
    [GeneratedRegex(@"^[A-Z][A-Z0-9_]*( [A-Z][A-Z0-9_]*)*(\s*\(\s*\d{1,3}\s*(,\s*\d{1,3}\s*)?\))?(\[\d*\])*$")]
    private static partial Regex SafeType();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
