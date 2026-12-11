using System.Diagnostics;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Tools.Python.Bridge;

namespace LocalMcp.Server.Tests.Tools.Python;

/// <summary>Which names <c>localmcp.workspace.import_file</c> accepts (WP 10B): files inside the run folder only.</summary>
public sealed class RunFilesTests : IDisposable
{
    private readonly string _root = BridgeFixture.NewRunFolder();
    private readonly string _run;
    private readonly string _outside;

    public RunFilesTests()
    {
        _run = Path.Combine(_root, "run");
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(Path.Combine(_run, "sub"));
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_run, "data.csv"), "a\n1\n");
        File.WriteAllText(Path.Combine(_run, "sub", "more.json"), "[]");
        File.WriteAllText(Path.Combine(_outside, "secret.csv"), "a\n1\n");
    }

    public void Dispose() => BridgeFixture.DeleteRunFolder(_root);

    [Theory]
    [InlineData("data.csv")]
    [InlineData("./data.csv")]
    [InlineData("sub/more.json")]
    [InlineData(@"sub\more.json")]
    [InlineData("sub//more.json")]
    public void A_file_in_the_run_folder_resolves_to_its_full_path(string name)
    {
        var expected = Path.GetFullPath(Path.Combine(_run, name.Replace('/', '\\')));
        Assert.Equal(expected, RunFiles.Resolve(_run, name));
    }

    [Fact]
    public void An_absolute_path_inside_the_run_folder_is_accepted()
    {
        var full = Path.Combine(_run, "sub", "more.json");
        Assert.Equal(full, RunFiles.Resolve(_run, full));
        Assert.Equal(full.ToUpperInvariant(), RunFiles.Resolve(_run + Path.DirectorySeparatorChar, full.ToUpperInvariant()).ToUpperInvariant());
    }

    [Theory]
    [InlineData("../outside/secret.csv", "must not contain '..'")]
    [InlineData(@"sub\..\data.csv", "must not contain '..'")]
    [InlineData("sub/../../outside/secret.csv", "must not contain '..'")]
    [InlineData(@"\\server\share\data.csv", "is a network or device path")]
    [InlineData(@"\\?\C:\data.csv", "is a network or device path")]
    [InlineData(@"\\.\COM1", "is a network or device path")]
    [InlineData("//server/share/x.csv", "is a network or device path")]
    [InlineData("data.csv:hidden", "is not a plain file path")]
    [InlineData("C:data.csv", "is not a plain file path")]
    [InlineData(@"\data.csv", "is relative to the root of a drive")]
    [InlineData("missing.csv", "does not exist in the run folder")]
    [InlineData("sub/missing/x.csv", "does not exist in the run folder")]
    [InlineData("sub", "is a folder, not a file")]
    [InlineData("sub/", "is a folder, not a file")]
    [InlineData(".", "is outside the run folder")]
    [InlineData("a\0b.csv", "is not a valid file name")]
    public void Names_that_leave_or_misname_the_run_folder_are_refused(string name, string reason)
    {
        var error = Assert.Throws<LocalMcpException>(() => RunFiles.Resolve(_run, name));
        Assert.Equal(ErrorCode.Usage, error.Code);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.StartsWith("localmcp.workspace.import_file(table, name): ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_absolute_path_outside_the_run_folder_is_refused()
    {
        var error = Assert.Throws<LocalMcpException>(() => RunFiles.Resolve(_run, Path.Combine(_outside, "secret.csv")));
        Assert.Contains("is outside the run folder", error.Message, StringComparison.Ordinal);

        // A sibling whose name starts like the run folder's is still outside it.
        Directory.CreateDirectory(_run + "2");
        File.WriteAllText(Path.Combine(_run + "2", "x.csv"), "a");
        error = Assert.Throws<LocalMcpException>(() => RunFiles.Resolve(_run, Path.Combine(_run + "2", "x.csv")));
        Assert.Contains("is outside the run folder", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_junction_leaving_the_run_folder_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions are Windows only.");
        var link = Path.Combine(_run, "linked");
        MakeJunction(link, _outside);
        Assert.True(File.Exists(Path.Combine(link, "secret.csv")));

        var error = Assert.Throws<LocalMcpException>(() => RunFiles.Resolve(_run, "linked/secret.csv"));
        Assert.Contains("passes through a link", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_junction_inside_the_run_folder_is_refused_too()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions are Windows only.");
        MakeJunction(Path.Combine(_run, "alias"), Path.Combine(_run, "sub"));
        var error = Assert.Throws<LocalMcpException>(() => RunFiles.Resolve(_run, "alias/more.json"));
        Assert.Contains("passes through a link", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_symbolic_link_to_a_file_is_refused()
    {
        var link = Path.Combine(_run, "link.csv");
        try
        {
            File.CreateSymbolicLink(link, Path.Combine(_outside, "secret.csv"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Creating a symbolic link needs Developer Mode or the privilege: {e.Message}");
        }

        var error = Assert.Throws<LocalMcpException>(() => RunFiles.Resolve(_run, "link.csv"));
        Assert.Contains("is or passes through a link", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A directory junction, which needs no privilege (mklink /J).</summary>
    private static void MakeJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.WaitForExit(30_000);
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
    }
}
