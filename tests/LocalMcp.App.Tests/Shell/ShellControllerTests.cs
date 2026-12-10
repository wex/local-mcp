using System.IO;
using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Tests.Shell;

public sealed class ShellControllerTests : IDisposable
{
    private readonly AppPaths _paths = AppPaths.ForTemp();

    public void Dispose() => ShellTestSupport.DeleteQuietly(_paths);

    [Fact]
    public void Closing_the_window_exits_the_app_once()
    {
        var controller = new ShellController();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;

        controller.OnMainWindowClosed();
        controller.OnMainWindowClosed();
        controller.Exit();

        Assert.True(controller.IsExiting);
        Assert.Equal(1, exits);
    }

    [Fact]
    public void Closing_the_window_while_exiting_raises_no_second_exit()
    {
        var controller = new ShellController();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;

        controller.Exit();
        controller.OnMainWindowClosed();

        Assert.Equal(1, exits);
    }

    [Fact]
    public void Session_end_closes_the_window_without_an_exit_request()
    {
        var controller = new ShellController();
        var exits = 0;
        controller.ExitRequested += (_, _) => exits++;

        controller.MarkExiting();
        controller.OnMainWindowClosed();

        Assert.True(controller.IsExiting);
        Assert.Equal(0, exits);
    }

    [Fact]
    public void Minimizing_the_window_hides_it_to_the_tray()
    {
        var controller = new ShellController();

        Assert.True(controller.OnMainWindowMinimized());
        Assert.False(controller.IsExiting);
    }

    [Fact]
    public void Minimizing_while_exiting_does_not_hide()
    {
        var controller = new ShellController();
        controller.MarkExiting();

        Assert.False(controller.OnMainWindowMinimized());
    }

    [Fact]
    public void Show_requests_stop_once_exiting()
    {
        var controller = new ShellController();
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

        store.Update(s => s with { LastPage = "Profiles" });

        Assert.StartsWith(_paths.SettingsDirectory, store.FilePath, StringComparison.Ordinal);
        Assert.True(File.Exists(store.FilePath));
        var reloaded = ShellTestSupport.NewSettingsStore(_paths).Load();
        Assert.Equal("Profiles", reloaded.LastPage);
    }

    [Fact]
    public void An_old_settings_file_with_the_tray_hint_still_loads_and_drops_it_on_save()
    {
        Directory.CreateDirectory(_paths.SettingsDirectory);
        var path = Path.Combine(_paths.SettingsDirectory, ShellSettingsStore.FileName);
        File.WriteAllText(path, """
            {
              "TrayHintShown": true,
              "LastPage": "Profiles",
              "Language": "fi"
            }
            """);
        Assert.Equal("fi", ShellSettingsStore.ReadLanguage(_paths));

        var store = ShellTestSupport.NewSettingsStore(_paths);
        Assert.Equal(new ShellSettings { LastPage = "Profiles", Language = "fi" }, store.Load());

        store.Update(s => s with { LastPage = "About" });

        var saved = File.ReadAllText(path);
        Assert.DoesNotContain("TrayHintShown", saved, StringComparison.Ordinal);
        Assert.Equal(new ShellSettings { LastPage = "About", Language = "fi" }, ShellTestSupport.NewSettingsStore(_paths).Load());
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
