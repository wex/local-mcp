using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Tests.Contracts;

public sealed class BridgeHandshakeTests
{
    [Fact]
    public void Hello_round_trips()
    {
        var line = BridgeHandshake.FormatHello("claude-code");
        Assert.Equal("LOCALMCP/1 client=claude-code\n", line);
        Assert.True(BridgeHandshake.TryParseHello(line.TrimEnd('\n'), out var label));
        Assert.Equal("claude-code", label);
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("  ", "unknown")]
    [InlineData("Claude Desktop", "Claude_Desktop")]
    [InlineData("a/b\\c\n", "a_b_c_")]
    [InlineData("vscode.copilot_1-2", "vscode.copilot_1-2")]
    public void Labels_are_sanitised(string? input, string expected) =>
        Assert.Equal(expected, BridgeHandshake.SanitizeLabel(input));

    [Fact]
    public void Long_labels_are_cut() =>
        Assert.Equal(BridgeHandshake.MaxLabelLength, BridgeHandshake.SanitizeLabel(new string('x', 200)).Length);

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\"}")]
    [InlineData("LOCALMCP/2 client=x")]
    [InlineData("")]
    public void Other_lines_are_not_a_hello(string line) =>
        Assert.False(BridgeHandshake.TryParseHello(line, out _));

    [Fact]
    public void Hello_without_label_is_unknown_client()
    {
        Assert.True(BridgeHandshake.TryParseHello("LOCALMCP/1", out var label));
        Assert.Equal(BridgeHandshake.UnknownClient, label);
    }

    [Fact]
    public void Error_line_is_single_line() =>
        Assert.Equal("ERR PAUSED a b\n", BridgeHandshake.FormatError("PAUSED", "a\nb"));
}
