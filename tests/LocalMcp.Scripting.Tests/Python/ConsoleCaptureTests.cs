using System.Text;
using LocalMcp.Scripting.Python;

namespace LocalMcp.Scripting.Tests.Python;

public sealed class ConsoleCaptureTests
{
    [Fact]
    public void Output_within_the_cap_is_kept_whole()
    {
        var capture = new ConsoleCapture(1024);
        capture.Append("hello "u8);
        capture.Append("wörld\n"u8);

        Assert.Equal(("hello wörld\n", false), capture.Result());
        Assert.Equal("wörld\n", capture.End(7));
    }

    [Fact]
    public void Longer_output_keeps_the_start_and_the_end_within_the_cap()
    {
        var capture = new ConsoleCapture(1024);
        var lines = Enumerable.Range(0, 500).Select(i => $"line {i:000}\n").ToList();
        foreach (var line in lines)
        {
            capture.Append(Encoding.UTF8.GetBytes(line));
        }

        var (text, truncated) = capture.Result();

        Assert.True(truncated);
        Assert.StartsWith("line 000\nline 001\n", text, StringComparison.Ordinal);
        Assert.EndsWith("line 498\nline 499\n", text, StringComparison.Ordinal);
        Assert.Contains("bytes cut ...]", text, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 1024, $"{Encoding.UTF8.GetByteCount(text)} bytes");
        Assert.EndsWith("line 499\n", capture.End(100), StringComparison.Ordinal);
        Assert.Equal(4500, capture.TotalBytes);
    }

    [Fact]
    public void Characters_are_never_split()
    {
        var capture = new ConsoleCapture(256);
        var text = string.Concat(Enumerable.Repeat("ä€😀", 200));
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < bytes.Length; i += 7)
        {
            capture.Append(bytes.AsSpan(i, Math.Min(7, bytes.Length - i)));
        }

        var (result, truncated) = capture.Result();

        Assert.True(truncated);
        Assert.DoesNotContain('�', result);
        Assert.DoesNotContain('�', capture.End(33));
    }

    [Fact]
    public void One_large_write_still_keeps_the_end()
    {
        var capture = new ConsoleCapture(1024);
        capture.Append(Encoding.UTF8.GetBytes(new string('a', 10_000) + "THE END"));

        Assert.EndsWith("THE END", capture.Result().Text, StringComparison.Ordinal);
        Assert.EndsWith("THE END", capture.End(50), StringComparison.Ordinal);
    }
}
