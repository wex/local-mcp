using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools;

namespace LocalMcp.Server.Tests.Tools;

public sealed class ToolArgumentsTests
{
    public static TheoryData<string, object?> Scalars => new()
    {
        { "null", null },
        { "\"\"", "" },
        { "\"?\"", "?" },
        { "true", true },
        { "false", false },
        { "0", 0L },
        { "-0", 0L },
        { "9223372036854775807", long.MaxValue },
        { "-9223372036854775808", long.MinValue },
        { "9223372036854775808", 9223372036854775808m },
        { "-9223372036854775809", -9223372036854775809m },
        { "1.0", 1L },
        { "1e3", 1000L },
        { "2.50", 2.5m },
        { "0.1", 0.1m },
        { "-123.456", -123.456m },
        { "1E-28", 1E-28m },
        { "1234567890123456789012345678", 1234567890123456789012345678m },
        { "12345678901234567890123456789", 12345678901234567890123456789d },
        { "0.12345678901234567890123456789", 0.12345678901234567890123456789d },
        { "1e-29", 1e-29d },
        { "1.5e300", 1.5e300d },
    };

    [Theory]
    [MemberData(nameof(Scalars))]
    public void Scalar_parameters_convert_to_driver_types(string json, object? expected)
    {
        var values = ToolArguments.ConvertParameters([JsonDocument.Parse(json).RootElement]);

        var value = Assert.Single(values);
        Assert.Equal(expected, value);
        Assert.Equal(expected?.GetType(), value?.GetType());
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    public void Number_beyond_double_is_USAGE(string json)
    {
        var ex = Assert.Throws<LocalMcpException>(() => ToolArguments.ConvertParameters([JsonDocument.Parse(json).RootElement]));
        Assert.Equal(ErrorCode.Usage, ex.Code);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Nested_values_are_USAGE(string json)
    {
        var ex = Assert.Throws<LocalMcpException>(() => ToolArguments.ConvertParameters([JsonDocument.Parse("1").RootElement, JsonDocument.Parse(json).RootElement]));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.StartsWith("params[1]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_params_are_empty()
    {
        Assert.Empty(ToolArguments.ConvertParameters(null));
        Assert.Empty(ToolArguments.ConvertParameters([]));
        Assert.Null(ToolArguments.ParametersJson(null));
        Assert.Null(ToolArguments.ParametersJson([]));
    }

    [Fact]
    public void Limits_are_null_when_none_is_given()
    {
        Assert.Null(ToolArguments.Limits());
        Assert.Equal(new RequestedLimits(5, null, TimeSpan.FromSeconds(2)), ToolArguments.Limits(maxRows: 5, timeoutSeconds: 2));
    }
}
