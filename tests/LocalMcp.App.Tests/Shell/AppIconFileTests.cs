using System.IO;
using LocalMcp.App.Shell.Tray;

namespace LocalMcp.App.Tests.Shell;

/// <summary>
/// Checks <c>assets/local-mcp.ico</c> against <see cref="AppIcon"/>. With
/// <c>LOCALMCP_WRITE_ICON=1</c> the test first regenerates the file (<c>build/make-icon.ps1</c>).
/// </summary>
public sealed class AppIconFileTests
{
    private const string WriteVariable = "LOCALMCP_WRITE_ICON";

    [Fact]
    public void Icon_file_has_every_size_as_32_bit_images()
    {
        var entries = IcoFile.Read(ReadIconFile());

        Assert.Equal(IcoFile.Sizes, entries.Select(e => e.Width));
        foreach (var entry in entries)
        {
            Assert.Equal(entry.Width, entry.Height);
            Assert.Equal(32, entry.BitCount);
            Assert.Equal(entry.Width >= IcoFile.PngFromSize, entry.IsPng);
        }
    }

    [Fact]
    public void Icon_file_matches_the_running_tray_drawing()
    {
        var entries = IcoFile.Read(ReadIconFile());

        ShellTestSupport.RunOnSta(() =>
        {
            foreach (var entry in entries)
            {
                var expected = IcoFile.Pixels(AppIcon.Render(entry.Width, paused: false));
                var actual = IcoFile.DecodePixels(entry);
                Assert.Equal(expected.Length, actual.Length);

                // Rendering can differ by a shade between machines; a changed drawing differs a lot.
                var difference = expected.Zip(actual, (a, b) => Math.Abs(a - b)).Average();
                Assert.True(
                    difference < 2.0,
                    $"The {entry.Width} px image differs from AppIcon (mean {difference:F2}); run build/make-icon.ps1.");
            }
        });
    }

    [Fact]
    public void Written_icon_reads_back_with_the_same_pixels()
    {
        ShellTestSupport.RunOnSta(() =>
        {
            var entries = IcoFile.Read(IcoFile.Generate());

            Assert.Equal(IcoFile.Sizes, entries.Select(e => e.Width));
            foreach (var entry in entries)
            {
                Assert.Equal(IcoFile.Pixels(AppIcon.Render(entry.Width, paused: false)), IcoFile.DecodePixels(entry));
            }
        });
    }

    private static byte[] ReadIconFile()
    {
        var path = IcoFile.RepositoryIconPath;
        if (Environment.GetEnvironmentVariable(WriteVariable) == "1")
        {
            byte[]? ico = null;
            ShellTestSupport.RunOnSta(() => ico = IcoFile.Generate());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, ico!);
        }

        return File.ReadAllBytes(path);
    }
}
