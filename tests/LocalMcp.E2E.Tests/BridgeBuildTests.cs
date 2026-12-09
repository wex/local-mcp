namespace LocalMcp.E2E.Tests;

/// <summary>
/// Wave 0 smoke test: the bridge executable is built next to the tests so end-to-end tests
/// (Integration 1) can launch it. <see cref="BridgePaths"/> is the helper they will use.
/// </summary>
public sealed class BridgeBuildTests
{
    [Fact]
    public void Bridge_executable_is_built() => Assert.True(File.Exists(BridgePaths.Executable), BridgePaths.Executable);
}

public static class BridgePaths
{
    /// <summary>Path of local-mcp-bridge.exe built in the same configuration as the tests.</summary>
    public static string Executable
    {
        get
        {
            // tests/LocalMcp.E2E.Tests/bin/<Configuration>/net10.0/
            var testOut = new DirectoryInfo(AppContext.BaseDirectory);
            var configuration = testOut.Parent!.Name;
            var repo = testOut.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
            var name = OperatingSystem.IsWindows() ? "local-mcp-bridge.exe" : "local-mcp-bridge";
            return Path.Combine(repo, "src", "LocalMcp.Bridge", "bin", configuration, "net10.0", name);
        }
    }
}
