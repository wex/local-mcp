using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Text.Json.Nodes;
using LocalMcp.Core.Data.Postgres;
using NpgsqlTypes;

namespace LocalMcp.Core.Tests.Data.Postgres;

public sealed class PostgresValueTests
{
    private static readonly long[] LargeAndSmall = [9_007_199_254_740_993L, 1L];

    private static readonly bool[] Bits = [true, false, true, false];

    private static string? Json(JsonNode? node) => node?.ToJsonString();

    [Theory]
    [InlineData(0, 0, 0L, "PT0S")]
    [InlineData(14, 3, 14_706_500_000L, "P1Y2M3DT4H5M6.5S")]
    [InlineData(-14, -3, -14_706_500_000L, "P-1Y-2M-3DT-4H-5M-6.5S")]
    [InlineData(0, 1, -3_600_000_000L, "P1DT-1H")]
    [InlineData(1, 0, 0L, "P1M")]
    [InlineData(0, 0, 1L, "PT0.000001S")]
    [InlineData(0, 0, 90_000_000L, "PT1M30S")]
    [InlineData(0, 0, 360_000_000_000L, "PT100H")]
    public void Interval_is_an_iso_8601_duration(int months, int days, long micros, string expected) =>
        Assert.Equal(expected, PostgresValues.FormatInterval(new NpgsqlInterval(months, days, micros)));

    [Fact]
    public void Interval_with_the_smallest_time_does_not_overflow() =>
        Assert.StartsWith("PT-2562047788H", PostgresValues.FormatInterval(new NpgsqlInterval(0, 0, long.MinValue)), StringComparison.Ordinal);

    [Fact]
    public void Timestamptz_is_rfc_3339_in_utc()
    {
        var value = new DateTime(2024, 1, 2, 1, 4, 5, DateTimeKind.Utc).AddTicks(1_234_560);
        Assert.Equal("2024-01-02T01:04:05.123456Z", PostgresValues.FormatTimestampTz(value));
        Assert.Equal("2024-01-02T01:04:05Z", PostgresValues.FormatTimestampTz(new DateTime(2024, 1, 2, 1, 4, 5, DateTimeKind.Utc)));
        Assert.Equal("2024-01-02T01:04:05.5Z", PostgresValues.FormatTimestampTz(new DateTime(2024, 1, 2, 1, 4, 5, 500, DateTimeKind.Utc)));
    }

    [Fact]
    public void Timestamp_without_time_zone_has_no_offset() =>
        Assert.Equal("2024-01-02T03:04:05.25", PostgresValues.FormatTimestamp(new DateTime(2024, 1, 2, 3, 4, 5, 250, DateTimeKind.Unspecified)));

    [Fact]
    public void Infinite_dates_and_timestamps_keep_their_postgresql_spelling()
    {
        Assert.Equal("infinity", PostgresValues.FormatTimestampTz(DateTime.MaxValue));
        Assert.Equal("-infinity", PostgresValues.FormatTimestampTz(DateTime.MinValue));
        Assert.Equal("infinity", PostgresValues.FormatTimestamp(DateTime.MaxValue));
        Assert.Equal("-infinity", PostgresValues.FormatDate(DateTime.MinValue));
        Assert.Equal("2024-02-29", PostgresValues.FormatDate(new DateTime(2024, 2, 29)));
    }

    [Fact]
    public void Time_and_timetz_are_formatted_like_postgresql()
    {
        Assert.Equal("13:14:15.5", PostgresValues.FormatTime(new TimeSpan(0, 13, 14, 15, 500)));
        Assert.Equal("00:00:00", PostgresValues.FormatTime(TimeSpan.Zero));
        Assert.Equal("24:00:00", PostgresValues.FormatTime(TimeSpan.FromHours(24)));
        Assert.Equal("13:14:15+02:00", PostgresValues.FormatTimeTz(new DateTimeOffset(1, 1, 2, 13, 14, 15, TimeSpan.FromHours(2))));
        Assert.Equal("13:14:15-05:30", PostgresValues.FormatTimeTz(new DateTimeOffset(1, 1, 2, 13, 14, 15, new TimeSpan(-5, -30, 0))));
    }

    [Fact]
    public void Numeric_text_is_exact_and_keeps_its_scale()
    {
        Assert.Equal("1.50", PostgresValues.FormatDecimal(1.50m));
        Assert.Equal("-79228162514264337593543950335", PostgresValues.FormatDecimal(decimal.MinValue));
        Assert.Equal("NaN", PostgresValues.FormatNumericDouble(double.NaN));
        Assert.Equal("Infinity", PostgresValues.FormatNumericDouble(double.PositiveInfinity));
        Assert.Equal("-Infinity", PostgresValues.FormatNumericDouble(double.NegativeInfinity));
    }

    private static byte[] Numeric(short weight, ushort dscale, ushort sign, params short[] digits)
    {
        var bytes = new byte[8 + (2 * digits.Length)];
        BinaryPrimitives.WriteInt16BigEndian(bytes, (short)digits.Length);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(2), weight);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), sign);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), dscale);
        for (var i = 0; i < digits.Length; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(8 + (2 * i)), digits[i]);
        }

        return bytes;
    }

    public static TheoryData<string, string> NumericCases() => new()
    {
        { "0", Convert.ToHexString(Numeric(0, 0, 0)) },
        { "0.00", Convert.ToHexString(Numeric(0, 2, 0)) },
        { "1.50", Convert.ToHexString(Numeric(0, 2, 0, 1, 5000)) },
        { "-12345.678", Convert.ToHexString(Numeric(1, 3, 0x4000, 1, 2345, 6780)) },
        { "0.0001", Convert.ToHexString(Numeric(-1, 4, 0, 1)) },
        { "0.000000012", Convert.ToHexString(Numeric(-2, 9, 0, 1, 2000)) },
        { "100000000", Convert.ToHexString(Numeric(2, 0, 0, 1)) },
        { "10000.5", Convert.ToHexString(Numeric(1, 1, 0, 1, 0, 5000)) },
        { "123456789012345678901234567890", Convert.ToHexString(Numeric(7, 0, 0, 12, 3456, 7890, 1234, 5678, 9012, 3456, 7890)) },
        { "NaN", Convert.ToHexString(Numeric(0, 0, 0xC000)) },
        { "Infinity", Convert.ToHexString(Numeric(0, 0, 0xD000)) },
        { "-Infinity", Convert.ToHexString(Numeric(0, 0, 0xF000)) },
    };

    [Theory]
    [MemberData(nameof(NumericCases))]
    public void Binary_numeric_decodes_to_postgresql_text(string expected, string hex)
    {
        Assert.True(PostgresValues.TryDecodeNumeric(Convert.FromHexString(hex), out var text));
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Malformed_binary_numeric_is_rejected()
    {
        Assert.False(PostgresValues.TryDecodeNumeric("1.50"u8, out _));
        Assert.False(PostgresValues.TryDecodeNumeric("12345678"u8, out _));
        Assert.False(PostgresValues.TryDecodeNumeric(Numeric(0, 0, 0x1234, 1), out _));
        Assert.False(PostgresValues.TryDecodeNumeric(Numeric(0, 0, 0, 10000), out _));
        Assert.False(PostgresValues.TryDecodeNumeric(Numeric(0, 0, 0xC000, 1), out _));
        Assert.False(PostgresValues.TryDecodeNumeric(Numeric(0, 0, 0, 1).AsSpan(0, 9), out _));
    }

    [Fact]
    public void Binary_numeric_arrays_decode_with_nulls_and_dimensions()
    {
        static byte[] Array(int[] dims, params byte[]?[] values)
        {
            var w = new List<byte>();
            void Int(int v)
            {
                var b = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(b, v);
                w.AddRange(b);
            }

            Int(dims.Length);
            Int(values.Any(v => v is null) ? 1 : 0);
            Int(1700);
            foreach (var d in dims)
            {
                Int(d);
                Int(1);
            }

            foreach (var v in values)
            {
                Int(v?.Length ?? -1);
                w.AddRange(v ?? []);
            }

            return [.. w];
        }

        var one = Numeric(0, 0, 0, 1);
        var nan = Numeric(0, 0, 0xC000);
        Assert.Equal("""["1",null,"NaN"]""", Json(PostgresValues.TryDecodeNumericArray(Array([3], one, null, nan))));
        Assert.Equal("""[["1","1"],["NaN",null]]""", Json(PostgresValues.TryDecodeNumericArray(Array([2, 2], one, one, nan, null))));
        Assert.Equal("[]", Json(PostgresValues.TryDecodeNumericArray(Array([]))));
        Assert.Null(PostgresValues.TryDecodeNumericArray(Array([3], one, null)));
        Assert.Null(PostgresValues.TryDecodeNumericArray("{1,2}"u8));
    }

    [Fact]
    public void Json_is_embedded_and_bad_json_falls_back_to_a_string()
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"a":1,"b":[true,null]}"""), PostgresValues.ParseJson("""{"a": 1, "b": [true, null]}""")));
        Assert.Null(PostgresValues.ParseJson("null"));
        Assert.Equal("\"x\"", Json(PostgresValues.ParseJson("\"x\"")));
        Assert.Equal("12345678901234567890123", Json(PostgresValues.ParseJson("12345678901234567890123")));

        var deep = new string('[', 300) + new string(']', 300);
        var fallback = PostgresValues.ParseJson(deep);
        Assert.Equal(deep, fallback!.GetValue<string>());
    }

    [Fact]
    public void Arrays_map_elements_and_keep_nulls_and_dimensions()
    {
        Assert.Equal("[1,null,3]", Json(PostgresValues.MapArray(new int?[] { 1, null, 3 }, "int4")));
        Assert.Equal("[[1,2],[3,4]]", Json(PostgresValues.MapArray(new[,] { { 1, 2 }, { 3, 4 } }, "int4")));
        Assert.Equal("[]", Json(PostgresValues.MapArray(Array.Empty<string>(), "text")));
        Assert.Equal("""["9007199254740993",1]""", Json(PostgresValues.MapArray(LargeAndSmall, "int8")));
        Assert.Equal("""["1.50","NaN"]""", Json(PostgresValues.MapArray(new object[] { 1.50m, double.NaN }, "numeric")));
        Assert.Equal("""[{"k":1},null]""", Json(PostgresValues.MapArray(new[] { """{"k": 1}""", null }, "jsonb")));
        Assert.Equal("""["2024-01-02T03:04:05Z"]""", Json(PostgresValues.MapArray(new[] { new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc) }, "timestamptz")));
        Assert.Equal("""["2024-01-02"]""", Json(PostgresValues.MapArray(new[] { new DateTime(2024, 1, 2) }, "date")));
        Assert.Equal("""["AQI="]""", Json(PostgresValues.MapArray(new[] { new byte[] { 1, 2 } }, "bytea")));
        Assert.Equal("""["P1M"]""", Json(PostgresValues.MapArray(new NpgsqlInterval?[] { new NpgsqlInterval(1, 0, 0) }, "interval")));
    }

    [Fact]
    public void Clr_values_map_with_the_spec_rules()
    {
        Assert.Null(PostgresValues.MapClrValue(null, null));
        Assert.Null(PostgresValues.MapClrValue(DBNull.Value, null));
        Assert.Equal("42", Json(PostgresValues.MapClrValue(42u, "oid")));
        Assert.Equal("\"x\"", Json(PostgresValues.MapClrValue('x', "char")));
        Assert.Equal("9007199254740992", Json(PostgresValues.MapClrValue(9_007_199_254_740_992L, "int8")));
        Assert.Equal("\"-9007199254740993\"", Json(PostgresValues.MapClrValue(-9_007_199_254_740_993L, "int8")));
        Assert.Equal("\"123456789012345678901234567890\"", Json(PostgresValues.MapClrValue(BigInteger.Parse("123456789012345678901234567890", CultureInfo.InvariantCulture), "numeric")));
        Assert.Equal("1.5", Json(PostgresValues.MapClrValue(1.5, "float8")));
        Assert.Equal("\"Infinity\"", Json(PostgresValues.MapClrValue(double.PositiveInfinity, "float8")));
        Assert.Equal("\"a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11\"", Json(PostgresValues.MapClrValue(Guid.Parse("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11"), "uuid")));
        Assert.Equal("\"10.0.0.1\"", Json(PostgresValues.MapClrValue(IPAddress.Parse("10.0.0.1"), "inet")));
        Assert.Equal("\"10.0.0.0/8\"", Json(PostgresValues.MapClrValue(IPNetwork.Parse("10.0.0.0/8"), "cidr")));
        Assert.Equal("\"08:00:2b:01:02:03\"", Json(PostgresValues.MapClrValue(PhysicalAddress.Parse("08-00-2B-01-02-03"), "macaddr")));
        Assert.Equal("\"1010\"", Json(PostgresValues.MapClrValue(new BitArray(Bits), "varbit")));
        Assert.Equal("""{"a":"1","b":null}""", Json(PostgresValues.MapClrValue(new Dictionary<string, string?> { ["a"] = "1", ["b"] = null }, "hstore")));
        Assert.Equal("""[1,"x",null]""", Json(PostgresValues.MapClrValue(new object?[] { 1, "x", DBNull.Value }, "record")));
        Assert.Equal("\"P1DT2H\"", Json(PostgresValues.MapClrValue(new TimeSpan(1, 2, 0, 0), "interval")));
        Assert.Equal("\"13:14:15\"", Json(PostgresValues.MapClrValue(new TimeSpan(13, 14, 15), "time")));
    }

    [Fact]
    public void Inet_omits_the_netmask_only_for_a_single_host()
    {
        Assert.Equal("192.168.0.1", PostgresValues.FormatInet(new NpgsqlInet(IPAddress.Parse("192.168.0.1"), 32)));
        Assert.Equal("192.168.0.1/24", PostgresValues.FormatInet(new NpgsqlInet(IPAddress.Parse("192.168.0.1"), 24)));
        Assert.Equal("::1", PostgresValues.FormatInet(new NpgsqlInet(IPAddress.IPv6Loopback, 128)));
        Assert.Equal("2001:db8::/32", PostgresValues.FormatInet(new NpgsqlInet(IPAddress.Parse("2001:db8::"), 32)));
    }

    [Fact]
    public void Npgsql_types_are_formatted_with_the_invariant_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fi-FI");
            Assert.Equal("\"[1.5,5)\"", Json(PostgresValues.MapClrValue(new NpgsqlRange<decimal>(1.5m, true, 5m, false), "numrange")));
            Assert.Equal("\"(1.5,2.25)\"", Json(PostgresValues.MapClrValue(new NpgsqlPoint(1.5, 2.25), "point")));
            Assert.Equal("fi-FI", CultureInfo.CurrentCulture.Name);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("int8", false, "INT8")]
    [InlineData("timestamptz", false, "TIMESTAMPTZ")]
    [InlineData("jsonb", false, "JSONB")]
    [InlineData("bpchar", false, "BPCHAR")]
    [InlineData("int4", true, "INT4[]")]
    [InlineData("my_enum", false, "MY_ENUM")]
    public void Column_type_names_are_upper_case_internal_names(string internalName, bool isArray, string expected) =>
        Assert.Equal(expected, PostgresTypeNames.ToColumnTypeName(internalName, isArray));
}
