using System.IO;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Tests.Shell;

public sealed class ShellControllerTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Fact]
    public void Closing_the_window_hides_it_to_the_tray_and_hints_once()
    {
        var controller = new ShellController(ShellTestSupport.NewSettingsStore(_paths));

        Assert.Equal(WindowCloseAction.HideToTrayWithHint, controller.OnMainWindowClosing());
        Assert.Equal(WindowCloseAction.HideToTray, controller.OnMainWindowClosing());
    }

    [Fact]
    public void The_hint_is_not_repeated_after_a_restart()
    {
        new ShellController(ShellTestSupport.NewSettingsStore(_paths)).OnMainWindowClosing();

        var afterRestart = new ShellController(ShellTestSupport.NewSettingsStore(_paths));

        Assert.Equal(WindowCloseAction.HideToTray, afterRestart.OnMainWindowClosing());
    }

    [Fact]
    public void Closing_while_exiting_closes_the_window()
    {
        var controller = new ShellController(ShellTestSupport.NewSettingsStore(_paths));
        controller.Exit();

        Assert.Equal(WindowCloseAction.Close, controller.OnMainWindowClosing());
    }

    [Fact]
    public void Session_end_closes_the_window_without_an_exit_request()
    {
        var controller = new ShellController(ShellTestSupport.NewSettingsStore(_paths));
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;

        controller.MarkExiting();

        Assert.Equal(WindowCloseAction.Close, controller.OnMainWindowClosing());
        Assert.Equal(0, exits);
    }

    [Fact]
    public void Show_requests_stop_once_exiting()
    {
        var controller = new ShellController(ShellTestSupport.NewSettingsStore(_paths));
        var shown = 0;
        controller.ShowMainWindowRequested += (_, _) => shown++;

        controller.ShowMainWindow();
        controller.Exit();
        controller.ShowMainWindow();

        Assert.Equal(1, shown);
    }

    [Fact]
    public void Settings_round_trip_through_the_settings_directory()
    {
        var store = ShellTestSupport.NewSettingsStore(_paths);
        Assert.Equal(new ShellSettings(), store.Load());

        store.Update(s => s with { LastPage = "Profiles", TrayHintShown = true });

        Assert.StartsWith(_paths.SettingsDirectory, store.FilePath, StringComparison.Ordinal);
        Assert.True(File.Exists(store.FilePath));
        var reloaded = ShellTestSupport.NewSettingsStore(_paths).Load();
        Assert.Equal("Profiles", reloaded.LastPage);
        Assert.True(reloaded.TrayHintShown);
    }

    [Fact]
    public void A_corrupt_settings_file_gives_the_defaults()
    {
        Directory.CreateDirectory(_paths.SettingsDirectory);
        File.WriteAllText(Path.Combine(_paths.SettingsDirectory, ShellSettingsStore.FileName), "{ not json");

        Assert.Equal(new ShellSettings(), ShellTestSupport.NewSettingsStore(_paths).Load());
    }

    [Fact]
    public void Options_take_the_minimized_switch_out_of_the_host_arguments()
    {
        var options = ShellOptions.Parse(["--minimized", "--Logging:LogLevel:Default", "Debug"]);

        Assert.True(options.StartMinimized);
        Assert.Equal(["--Logging:LogLevel:Default", "Debug"], options.HostArguments);
        Assert.False(ShellOptions.Parse([]).StartMinimized);
    }
}
