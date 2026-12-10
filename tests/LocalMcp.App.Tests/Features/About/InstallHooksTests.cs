using LocalMcp.App.Features.About;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Features.About;

public sealed class InstallHooksTests
{
    private const string InstallRoot = @"C:\Users\someone\AppData\Local\local-mcp";

    [Fact]
    public void Uninstall_removes_start_with_windows_when_it_points_into_the_installation()
    {
        var runKey = new MemoryRunKey();
        runKey.SetValue(StartupRegistration.ValueName, $"\"{InstallRoot}\\current\\LocalMcp.exe\" --minimized");

        Assert.True(InstallHooks.RemoveStartupRegistration(runKey, InstallRoot));
        Assert.Null(runKey.GetValue(StartupRegistration.ValueName));
    }

    [Theory]
    [InlineData(@"""C:\git\local-mcp\src\LocalMcp.App\bin\Debug\net10.0-windows\LocalMcp.exe"" --minimized")]
    [InlineData(@"""C:\Users\someone\AppData\Local\local-mcp-other\LocalMcp.exe"" --minimized")]
    public void Uninstall_leaves_a_registration_of_another_copy_alone(string command)
    {
        var runKey = new MemoryRunKey();
        runKey.SetValue(StartupRegistration.ValueName, command);

        Assert.False(InstallHooks.RemoveStartupRegistration(runKey, InstallRoot));
        Assert.Equal(command, runKey.GetValue(StartupRegistration.ValueName));
    }

    [Fact]
    public void Uninstall_without_a_registration_does_nothing()
    {
        Assert.False(InstallHooks.RemoveStartupRegistration(new MemoryRunKey(), InstallRoot));
    }

    private sealed class MemoryRunKey : IRunKey
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? GetValue(string name) => _values.TryGetValue(name, out var value) ? value : null;

        public void SetValue(string name, string value) => _values[name] = value;

        public void DeleteValue(string name) => _values.Remove(name);
    }
}
