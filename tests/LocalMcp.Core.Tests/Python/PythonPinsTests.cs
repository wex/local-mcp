using System.Text.RegularExpressions;
using LocalMcp.Core.Python;

namespace LocalMcp.Core.Tests.Python;

/// <summary>The pins are well-formed, so a hand edit (docs/python-runtime.md) cannot slip through broken.</summary>
public sealed class PythonPinsTests
{
    [Fact]
    public void The_pins_are_well_formed()
    {
        Assert.Matches(new Regex(@"^\d+\.\d+\.\d+$"), PythonPins.UvVersion);
        Assert.Matches(new Regex(@"^3\.\d+\.\d+$"), PythonPins.PythonVersion);
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), PythonPins.UvSha256);
        Assert.False(string.IsNullOrWhiteSpace(PythonPins.UvSigner));
        Assert.InRange(PythonPins.UvAssetBytes, 1024 * 1024, PythonPins.MaxUvExeBytes);
    }

    [Fact]
    public void The_download_is_the_pinned_release()
    {
        Assert.Equal(
            $"https://github.com/astral-sh/uv/releases/download/{PythonPins.UvVersion}/uv-x86_64-pc-windows-msvc.zip",
            PythonPins.UvDownloadUrl.AbsoluteUri);
    }
}
