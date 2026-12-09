using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using LocalMcp.Core.Data;

namespace LocalMcp.Core.Tests.Data;

/// <summary>The SPEC 6 mapping for CLR values the PostgreSQL and MySQL drivers return but SQLite does not.</summary>
public sealed class ValueMapperTests
{
    private static string Json(object? value) => ValueMapper.Map(value)?.ToJsonString(DataTestJson.Relaxed) ?? "null";

    [Fact]
    public void Null_and_dbnull_are_null()
    {
        Assert.Equal("null", Json(null));
        Assert.Equal("null", Json(DBNull.Value));
    }

    [Fact]
    public void Integers_switch_to_strings_beyond_2_pow_53()
    {
        Assert.Equal("7", Json(7));
        Assert.Equal("7", Json((short)7));
        Assert.Equal("9007199254740991", Json(9_007_199_254_740_991L));
        Assert.Equal("\"9007199254740992\"", Json(9_007_199_254_740_992L));
        Assert.Equal("\"18446744073709551615\"", Json(ulong.MaxValue));
        Assert.Equal("12", Json(12UL));
        Assert.Equal("\"123456789012345678901234567890\"", Json(BigInteger.Parse("123456789012345678901234567890", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("-5", Json(new BigInteger(-5)));
        Assert.Equal("\"170141183460469231731687303715884105727\"", Json(Int128.MaxValue));
    }

    [Fact]
    public void Decimals_are_strings_with_their_scale()
    {
        Assert.Equal("\"12.50\"", Json(12.50m));
        Assert.Equal("\"79228162514264337593543950335\"", Json(decimal.MaxValue));
    }

    [Fact]
    public void Floating_point_non_finite_values_are_strings()
    {
        Assert.Equal("0.1", Json(0.1));
        Assert.Equal("0.1", Json(0.1f));
        Assert.Equal("\"NaN\"", Json(double.NaN));
        Assert.Equal("\"Infinity\"", Json(double.PositiveInfinity));
        Assert.Equal("\"-Infinity\"", Json(float.NegativeInfinity));
        Assert.Equal("\"NaN\"", Json(float.NaN));
    }

    [Fact]
    public void Timestamps_are_rfc3339()
    {
        Assert.Equal("\"2024-01-02T03:04:05\"", Json(new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Unspecified)));
        Assert.Equal("\"2024-01-02T03:04:05.25Z\"", Json(new DateTime(2024, 1, 2, 3, 4, 5, 250, DateTimeKind.Utc)));
        Assert.Equal("\"2024-01-02T03:04:05+02:00\"", Json(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))));
        Assert.Equal("\"2024-01-02T03:04:05.1234567-05:30\"", Json(new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.FromHours(-5.5)).AddTicks(1_234_567)));
        Assert.Equal("\"2024-01-02\"", Json(new DateOnly(2024, 1, 2)));
        Assert.Equal("\"13:14:15\"", Json(new TimeOnly(13, 14, 15)));

        var local = new DateTime(2024, 6, 1, 12, 0, 0, DateTimeKind.Local);
        var offset = new DateTimeOffset(local).Offset;
        var expectedOffset = (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString("hh\\:mm", CultureInfo.InvariantCulture);
        Assert.Equal($"\"2024-06-01T12:00:00{expectedOffset}\"", Json(local));
    }

    [Fact]
    public void Bytes_guids_and_booleans()
    {
        Assert.Equal("\"AQID\"", Json(new byte[] { 1, 2, 3 }));
        Assert.Equal("\"0f8fad5b-d9cb-469f-a165-70867728950e\"", Json(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")));
        Assert.Equal("true", Json(true));
        Assert.Equal("false", Json(false));
    }

    [Fact]
    public void Json_nodes_are_embedded()
    {
        Assert.Equal("{\"a\":[1,2]}", Json(JsonNode.Parse("{\"a\":[1,2]}")));
    }
}
