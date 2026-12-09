using LocalMcp.App.Shell;

namespace LocalMcp.App.Tests.Shell;

public sealed class StartWithWindowsTests
{
    private const string Exe = ShellTestSupport.ExePath;

    [Fact]
    public void Enable_writes_a_quoted_command_that_starts_in_the_tray()
    {
        var key = new FakeRunKey();
        var registration = new StartupRegistration(key, Exe, _ => true);

        Assert.False(registration.IsEnabled);
        registration.Enable();

        Assert.True(registration.IsEnabled);
        Assert.Equal($"\"{Exe}\" --minimized", key.Values[StartupRegistration.ValueName]);
    }

    [Fact]
    public void Disable_removes_the_value_and_is_idempotent()
    {
        var key = new FakeRunKey();
        var registration = new StartupRegistration(key, Exe, _ => true);
        registration.Enable();

        registration.Disable();
        registration.Disable();

        Assert.False(registration.IsEnabled);
        Assert.Empty(key.Values);
    }

    [Fact]
    public void Other_values_under_the_run_key_are_left_alone()
    {
        var key = new FakeRunKey();
        key.Values["SomeOtherApp"] = "other.exe";
        var registration = new StartupRegistration(key, Exe, _ => true);

        registration.Enable();
        registration.Disable();

        Assert.Equal("other.exe", Assert.Single(key.Values).Value);
    }

    [Fact]
    public void Repair_points_a_stale_registration_at_this_executable()
    {
        var key = new FakeRunKey();
        key.Values[StartupRegistration.ValueName] = "\"C:\\old place\\LocalMcp.exe\" --minimized";
        var registration = new StartupRegistration(key, Exe, path => path == Exe);

        Assert.True(registration.RepairIfStale());
        Assert.Equal(registration.Command, key.Values[StartupRegistration.ValueName]);
    }

    [Fact]
    public void Repair_leaves_a_registration_of_another_existing_copy_alone()
    {
        var key = new FakeRunKey();
        const string other = "\"C:\\installed\\LocalMcp.exe\" --minimized";
        key.Values[StartupRegistration.ValueName] = other;
        var registration = new StartupRegistration(key, Exe, _ => true);

        Assert.False(registration.RepairIfStale());
        Assert.Equal(other, key.Values[StartupRegistration.ValueName]);
    }

    [Fact]
    public void Repair_does_not_enable_a_disabled_setting()
    {
        var key = new FakeRunKey();
        var registration = new StartupRegistration(key, Exe, _ => false);

        Assert.False(registration.RepairIfStale());
        Assert.Empty(key.Values);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\x\\LocalMcp.exe\" --minimized", "C:\\Program Files\\x\\LocalMcp.exe")]
    [InlineData("C:\\x\\LocalMcp.exe --minimized", "C:\\x\\LocalMcp.exe")]
    [InlineData("C:\\x\\LocalMcp.exe", "C:\\x\\LocalMcp.exe")]
    [InlineData("  \"C:\\x\\a.exe\"", "C:\\x\\a.exe")]
    [InlineData("\"unterminated", null)]
    [InlineData("", null)]
    public void Executable_path_is_extracted_from_a_command(string command, string? expected) =>
        Assert.Equal(expected, StartupRegistration.ExtractExecutablePath(command));

    [Fact]
    public void View_model_reads_and_writes_the_registry()
    {
        var key = new FakeRunKey();
        key.Values[StartupRegistration.ValueName] = $"\"{Exe}\" --minimized";
        var vm = ShellTestSupport.NewStartWithWindows(key);
        Assert.True(vm.IsEnabled);

        vm.IsEnabled = false;
        Assert.Empty(key.Values);

        vm.ToggleCommand.Execute(null);
        Assert.True(vm.IsEnabled);
        Assert.True(key.Values.ContainsKey(StartupRegistration.ValueName));
        Assert.Null(vm.Error);
    }

    [Fact]
    public void View_model_reports_a_registry_failure_and_keeps_the_real_state()
    {
        var key = new FakeRunKey();
        var vm = ShellTestSupport.NewStartWithWindows(key);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        key.Failure = new UnauthorizedAccessException("Blocked by policy.");
        vm.IsEnabled = true;

        Assert.False(vm.IsEnabled);
        Assert.Contains("Blocked by policy.", vm.Error, StringComparison.Ordinal);
        Assert.Contains(nameof(StartWithWindowsViewModel.IsEnabled), raised);

        key.Failure = null;
        vm.IsEnabled = true;
        Assert.True(vm.IsEnabled);
        Assert.Null(vm.Error);
    }
}
