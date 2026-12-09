using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace LocalMcp.Core.Data;

/// <summary>
/// The generic SPEC 6 type mapping from CLR values (as ADO.NET readers return them) to JSON.
/// Drivers handle engine-specific values first through <c>IDatabaseDriver.TryReadValue</c>
/// and may call this class for the parts that are generic.
/// </summary>
internal static class ValueMapper
{
    /// <summary>2^53 - 1, the largest integer a JSON number carries without loss in every client.</summary>
    public const long MaxSafeInteger = 9_007_199_254_740_991;

    private const string DateTimeFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF";

    /// <summary>Maps one non-driver-specific value. Null and <see cref="DBNull"/> become JSON null.</summary>
    public static JsonNode? Map(object? value) => value switch
    {
        null or DBNull => null,
        bool b => JsonValue.Create(b),
        string s => JsonValue.Create(s),
        char c => JsonValue.Create(c.ToString()),
        sbyte n => JsonValue.Create((long)n),
        byte n => JsonValue.Create((long)n),
        short n => JsonValue.Create((long)n),
        ushort n => JsonValue.Create((long)n),
        int n => JsonValue.Create((long)n),
        uint n => JsonValue.Create((long)n),
        long n => Integer(n),
        ulong n => n <= MaxSafeInteger ? JsonValue.Create((long)n) : JsonValue.Create(n.ToString(CultureInfo.InvariantCulture)),
        Int128 n => Integer((BigInteger)n),
        UInt128 n => Integer((BigInteger)n),
        BigInteger n => Integer(n),
        decimal d => JsonValue.Create(d.ToString(CultureInfo.InvariantCulture)),
        double d => Floating(d),
        float f => float.IsFinite(f) ? JsonValue.Create(f) : NonFinite(f),
        Half h => Floating((double)h),
        DateTime dt => JsonValue.Create(FormatDateTime(dt)),
        DateTimeOffset dto => JsonValue.Create(FormatDateTimeOffset(dto)),
        DateOnly d => JsonValue.Create(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly t => JsonValue.Create(t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        TimeSpan ts => JsonValue.Create(ts.ToString("c", CultureInfo.InvariantCulture)),
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        ReadOnlyMemory<byte> memory => JsonValue.Create(Convert.ToBase64String(memory.Span)),
        Guid g => JsonValue.Create(g.ToString("D")),
        JsonNode node => node.DeepClone(),
        IFormattable formattable => JsonValue.Create(formattable.ToString(null, CultureInfo.InvariantCulture)),
        _ => JsonValue.Create(value.ToString()),
    };

    /// <summary>An integer as a number when it is within +/-(2^53 - 1), otherwise as a string.</summary>
    public static JsonNode Integer(long value) =>
        value is >= -MaxSafeInteger and <= MaxSafeInteger
            ? JsonValue.Create(value)
            : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture));

    /// <inheritdoc cref="Integer(long)"/>
    public static JsonNode Integer(BigInteger value) =>
        BigInteger.Abs(value) <= MaxSafeInteger
            ? JsonValue.Create((long)value)
            : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture));

    /// <summary>A floating point number; NaN and the infinities become the strings NaN, Infinity and -Infinity.</summary>
    public static JsonNode Floating(double value) =>
        double.IsFinite(value) ? JsonValue.Create(value) : NonFinite(value);

    /// <summary>
    /// RFC 3339 for <see cref="DateTimeKind.Utc"/> (with <c>Z</c>) and <see cref="DateTimeKind.Local"/>
    /// (with the local offset); <see cref="DateTimeKind.Unspecified"/> has no offset. Fractional
    /// seconds appear only when non-zero.
    /// </summary>
    public static string FormatDateTime(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value.ToString(DateTimeFormat, CultureInfo.InvariantCulture) + "Z",
        DateTimeKind.Local => FormatDateTimeOffset(new DateTimeOffset(value)),
        _ => value.ToString(DateTimeFormat, CultureInfo.InvariantCulture),
    };

    public static string FormatDateTimeOffset(DateTimeOffset value) =>
        value.ToString(DateTimeFormat + "zzz", CultureInfo.InvariantCulture);

    private static JsonValue NonFinite(double value) =>
        JsonValue.Create(double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity");
}
