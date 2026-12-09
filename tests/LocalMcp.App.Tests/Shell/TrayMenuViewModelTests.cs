using LocalMcp.App.Shell;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Tests.Shell;

public sealed class TrayMenuViewModelTests : IDisposable
{
    private readonly PauseState _state = new();
    private readonly PauseSwitchViewModel _pause;
    private readonly FakeRunKey _runKey = new();
    private readonly ShellController _controller;
    private readonly TrayMenuViewModel _tray;

    public TrayMenuViewModelTests()
    {
        _pause = new PauseSwitchViewModel(_state);
        _controller = new ShellController(ShellTestSupport.NewSettingsStore());
        _tray = new TrayMenuViewModel(_controller, _pause, ShellTestSupport.NewStartWithWindows(_runKey));
    }

    public void Dispose()
    {
        _tray.Dispose();
        _pause.Dispose();
        _state.Dispose();
    }

    [Fact]
    public void Menu_has_open_pause_start_with_windows_and_exit()
    {
        var texts = _tray.BuildMenu().Where(i => !i.IsSeparator).Select(i => i.Text).ToList();

        Assert.Equal(["Open local-mcp", "Pause", "Start with Windows", "Exit"], texts);
        Assert.True(_tray.BuildMenu()[0].IsDefault);
    }

    [Fact]
    public void Pause_item_reflects_and_changes_the_state()
    {
        var pauseItem = _tray.BuildMenu().Single(i => i.Text == "Pause");
        pauseItem.Command!.Execute(null);

        Assert.True(_state.IsPaused);
        Assert.Contains(_tray.BuildMenu(), i => i.Text == "Resume");
        Assert.DoesNotContain(_tray.BuildMenu(), i => i.Text == "Pause");

        _tray.BuildMenu().Single(i => i.Text == "Resume").Command!.Execute(null);
        Assert.False(_state.IsPaused);
    }

    [Fact]
    public void Tooltip_and_icon_follow_the_pause_state()
    {
        var appearanceChanges = 0;
        _tray.AppearanceChanged += (_, _) => appearanceChanges++;

        Assert.Equal("local-mcp: Running", _tray.ToolTip);
        Assert.False(_tray.IsPaused);

        _state.Pause();

        Assert.Equal(1, appearanceChanges);
        Assert.Equal("local-mcp: Paused", _tray.ToolTip);
        Assert.True(_tray.IsPaused);
    }

    [Fact]
    public void Start_with_windows_item_is_checked_from_the_registry_and_toggles_it()
    {
        Assert.False(StartItem().IsChecked);

        StartItem().Command!.Execute(null);
        Assert.True(_runKey.Values.ContainsKey(StartupRegistration.ValueName));
        Assert.True(StartItem().IsChecked);

        StartItem().Command!.Execute(null);
        Assert.False(_runKey.Values.ContainsKey(StartupRegistration.ValueName));
        Assert.False(StartItem().IsChecked);
    }

    [Fact]
    public void Menu_picks_up_registry_changes_made_outside_the_app()
    {
        _runKey.Values[StartupRegistration.ValueName] = "\"C:\\other\\LocalMcp.exe\" --minimized";

        Assert.True(StartItem().IsChecked);
    }

    [Fact]
    public void Open_asks_the_shell_to_show_the_window()
    {
        var shown = 0;
        _controller.ShowMainWindowRequested += (_, _) => shown++;

        _tray.BuildMenu().Single(i => i.Text == "Open local-mcp").Command!.Execute(null);
        _tray.OpenCommand.Execute(null);

        Assert.Equal(2, shown);
    }

    [Fact]
    public void Exit_asks_the_shell_to_exit_once()
    {
        var exits = 0;
        _controller.ExitRequested += (_, _) => exits++;

        _tray.BuildMenu().Single(i => i.Text == "Exit").Command!.Execute(null);
        _tray.ExitCommand.Execute(null);

        Assert.Equal(1, exits);
        Assert.True(_controller.IsExiting);
    }

    private TrayMenuItem StartItem() => _tray.BuildMenu().Single(i => i.Text == "Start with Windows");
}
