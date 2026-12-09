using System.Text.Json.Nodes;
using LocalMcp.Core.Data.MySql;
using MySqlConnector;

namespace LocalMcp.Core.Tests.Data.MySql;

public sealed class MySqlValuesTests
{
    private readonly MySqlDriver _driver = new();

    [Theory]
    [InlineData("BIGINT", typeof(long), "BIGINT")]
    [InlineData("BIGINT", typeof(ulong), "BIGINT UNSIGNED")]
    [InlineData("INT", typeof(uint), "INT UNSIGNED")]
    [InlineData("MEDIUMINT", typeof(uint), "MEDIUMINT UNSIGNED")]
    [InlineData("SMALLINT", typeof(ushort), "SMALLINT UNSIGNED")]
    [InlineData("TINYINT", typeof(byte), "TINYINT UNSIGNED")]
    [InlineData("TINYINT", typeof(sbyte), "TINYINT")]
    [InlineData("TINYINT", typeof(bool), "TINYINT")]
    [InlineData("BIT", typeof(ulong), "BIT")]
    [InlineData("varchar", typeof(string), "VARCHAR")]
    [InlineData("JSON", typeof(string), "JSON")]
    [InlineData("DECIMAL", typeof(decimal), "DECIMAL")]
    public void Column_type_names_are_upper_case_and_mark_unsigned(string dataTypeName, Type fieldType, string expected)
    {
        using var reader = new FakeDataReader((dataTypeName, fieldType, 0));
        Assert.Equal(expected, _driver.GetColumnTypeName(reader, 0));
    }

    [Fact]
    public void Json_columns_become_embedded_json()
    {
        using var reader = new FakeDataReader(
            ("JSON", typeof(string), """{"a": [1, 2, {"b": null}]}"""),
            ("JSON", typeof(string), "null"),
            ("JSON", typeof(string), "not json"));

        Assert.True(_driver.TryReadValue(reader, 0, out var obj));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"a":[1,2,{"b":null}]}"""), obj));

        Assert.True(_driver.TryReadValue(reader, 1, out var jsonNull));
        Assert.Null(jsonNull);

        Assert.True(_driver.TryReadValue(reader, 2, out var text));
        Assert.Equal("not json", text!.GetValue<string>());
    }

    [Fact]
    public void Decimals_are_strings()
    {
        using var reader = new FakeDataReader(("DECIMAL", typeof(decimal), 12.3400m));
        Assert.True(_driver.TryReadValue(reader, 0, out var value));
        Assert.Equal("12.3400", value!.GetValue<string>());
    }

    [Fact]
    public void Unsigned_integers_beyond_two_to_the_53_are_strings()
    {
        using var reader = new FakeDataReader(
            ("BIGINT", typeof(ulong), ulong.MaxValue),
            ("BIGINT", typeof(ulong), 9_007_199_254_740_992UL),
            ("BIGINT", typeof(ulong), 9_007_199_254_740_993UL),
            ("BIT", typeof(ulong), 165UL),
            ("INT", typeof(uint), uint.MaxValue),
            ("SMALLINT", typeof(ushort), (ushort)65535),
            ("TINYINT", typeof(byte), (byte)255),
            ("TINYINT", typeof(sbyte), (sbyte)-128));

        Assert.Equal("18446744073709551615", Read(reader, 0)!.GetValue<string>());
        Assert.Equal(9_007_199_254_740_992L, Read(reader, 1)!.GetValue<long>());
        Assert.Equal("9007199254740993", Read(reader, 2)!.GetValue<string>());
        Assert.Equal(165L, Read(reader, 3)!.GetValue<long>());
        Assert.Equal(4_294_967_295L, Read(reader, 4)!.GetValue<long>());
        Assert.Equal(65535L, Read(reader, 5)!.GetValue<long>());
        Assert.Equal(255L, Read(reader, 6)!.GetValue<long>());
        Assert.Equal(-128L, Read(reader, 7)!.GetValue<long>());
    }

    [Fact]
    public void Dates_times_and_zero_dates_are_formatted()
    {
        using var reader = new FakeDataReader(
            ("DATETIME", typeof(DateTime), new MySqlDateTime(2024, 2, 29, 13, 14, 15, 123456)),
            ("TIMESTAMP", typeof(DateTime), new MySqlDateTime(2024, 1, 2, 3, 4, 5, 0)),
            ("DATE", typeof(DateTime), new MySqlDateTime(2024, 1, 2, 0, 0, 0, 0)),
            ("DATETIME", typeof(DateTime), new MySqlDateTime(0, 0, 0, 0, 0, 0, 0)),
            ("DATE", typeof(DateTime), new MySqlDateTime(0, 0, 0, 0, 0, 0, 0)),
            ("DATETIME", typeof(DateTime), new MySqlDateTime(2024, 0, 15, 1, 2, 3, 0)),
            ("DATETIME", typeof(DateTime), new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Unspecified)));

        Assert.Equal("2024-02-29T13:14:15.123456", Read(reader, 0)!.GetValue<string>());
        Assert.Equal("2024-01-02T03:04:05", Read(reader, 1)!.GetValue<string>());
        Assert.Equal("2024-01-02", Read(reader, 2)!.GetValue<string>());
        Assert.Equal("0000-00-00 00:00:00", Read(reader, 3)!.GetValue<string>());
        Assert.Equal("0000-00-00", Read(reader, 4)!.GetValue<string>());
        Assert.Equal("2024-00-15 01:02:03", Read(reader, 5)!.GetValue<string>());
        Assert.Equal("2020-05-06T07:08:09", Read(reader, 6)!.GetValue<string>());
    }

    [Theory]
    [InlineData(0, 0, 0, 0, "00:00:00")]
    [InlineData(838, 59, 59, 0, "838:59:59")]
    [InlineData(-838, -59, -59, 0, "-838:59:59")]
    [InlineData(1, 2, 3, 500_000, "01:02:03.500000")]
    [InlineData(-1, -2, -3, -1, "-01:02:03.000001")]
    public void Time_keeps_mysql_duration_form(int hours, int minutes, int seconds, int microseconds, string expected)
    {
        var value = new TimeSpan(0, hours, minutes, seconds) + TimeSpan.FromTicks(microseconds * 10L);
        Assert.Equal(expected, MySqlValues.FormatTime(value));
    }

    [Fact]
    public void Floats_widen_without_binary_noise()
    {
        using var reader = new FakeDataReader(("FLOAT", typeof(float), 0.1f));
        Assert.Equal(0.1, Read(reader, 0)!.GetValue<double>());
    }

    [Fact]
    public void Values_the_pipeline_maps_are_left_alone()
    {
        using var reader = new FakeDataReader(
            ("BIGINT", typeof(long), 9_007_199_254_740_993L),
            ("INT", typeof(int), 42),
            ("DOUBLE", typeof(double), 1.5),
            ("VARCHAR", typeof(string), "x"),
            ("ENUM", typeof(string), "b"),
            ("SET", typeof(string), "x,y"),
            ("YEAR", typeof(int), 2024),
            ("BLOB", typeof(byte[]), new byte[] { 1, 2 }),
            ("TINYINT", typeof(bool), true));

        for (var i = 0; i < reader.FieldCount; i++)
        {
            Assert.False(_driver.TryReadValue(reader, i, out var value));
            Assert.Null(value);
        }
    }

    private JsonNode? Read(FakeDataReader reader, int ordinal)
    {
        Assert.True(_driver.TryReadValue(reader, ordinal, out var value));
        return value;
    }
}
