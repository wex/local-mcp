using LocalMcp.App.Shell;
using LocalMcp.App.Shell.Tray;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Shell;

/// <summary>The tray's remote access switch (decision 0001, 4.6: the kill switch).</summary>
public sealed class TrayRemoteAccessTests : IDisposable
{
    private const string Url = "https://abc123-47822.euw.devtunnels.ms";

    private readonly PauseState _state = new();
    private readonly PauseSwitchViewModel _pause;
    private readonly ShellController _controller;
    private readonly InMemoryRemoteAccessSettings _remote = new();
    private readonly FakePage _page = new();
    private readonly PairingWindow _pairing = new(TimeProvider.System);
    private readonly TrayMenuViewModel _tray;

    public TrayRemoteAccessTests()
    {
        _pause = new PauseSwitchViewModel(_state);
        _controller = new ShellController(ShellTestSupport.NewSettingsStore());
        _tray = new TrayMenuViewModel(_controller, _pause, ShellTestSupport.NewStartWithWindows(new FakeRunKey()), _remote, _page, _pairing);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _tray.Dispose();
        _pause.Dispose();
        _state.Dispose();
        _pairing.Dispose();
    }

    private List<string> Texts() => _tray.BuildMenu().Where(i => !i.IsSeparator).Select(i => i.Text).ToList();

    [Fact]
    public void Without_a_public_url_there_is_no_remote_access_item()
    {
        Assert.Equal(["Open local-mcp", "Pause", "Start with Windows", "Exit"], Texts());
        Assert.False(_tray.IsRemoteAccessConfigured);
    }

    [Fact]
    public async Task When_configured_and_off_the_item_opens_the_clients_page_to_turn_it_on()
    {
        await _remote.SaveAsync(new RemoteAccessOptions { PublicBaseUrl = Url }, Ct);

        Assert.Equal(["Open local-mcp", "Pause", TrayMenuViewModel.TurnOnRemoteAccessText, "Start with Windows", "Exit"], Texts());
        var item = _tray.BuildMenu().Single(i => i.Text == TrayMenuViewModel.TurnOnRemoteAccessText);
        Assert.False(item.IsChecked);

        item.Command!.Execute(null);

        Assert.Equal(1, _page.Shown);
        Assert.False(_remote.Current.Enabled);
    }

    [Fact]
    public async Task When_on_the_checked_item_turns_remote_access_off_at_once()
    {
        await _remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url, Port = 48000 }, Ct);
        _pairing.Open(TimeSpan.FromMinutes(5));
        var appearanceChanges = 0;
        _tray.AppearanceChanged += (_, _) => appearanceChanges++;
        Assert.Equal("local-mcp: Running, remote access on", _tray.ToolTip);

        var item = _tray.BuildMenu().Single(i => i.Text == TrayMenuViewModel.RemoteAccessText);
        Assert.True(item.IsChecked);
        await _tray.TurnOffRemoteAccessCommand.ExecuteAsync(null);

        Assert.False(_remote.Current.Enabled);
        Assert.Equal(Url, _remote.Current.PublicBaseUrl);
        Assert.Equal(48000, _remote.Current.Port);
        Assert.False(_pairing.IsOpen);
        Assert.Equal(0, _page.Shown);
        Assert.Equal(1, appearanceChanges);
        Assert.Equal("local-mcp: Running", _tray.ToolTip);
        Assert.Contains(TrayMenuViewModel.TurnOnRemoteAccessText, Texts());
    }

    [Fact]
    public async Task The_menu_item_command_is_the_same_kill_switch()
    {
        await _remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, Ct);

        _tray.BuildMenu().Single(i => i.Text == TrayMenuViewModel.RemoteAccessText).Command!.Execute(null);

        Assert.False(_remote.Current.Enabled);
    }

    [Fact]
    public void Without_remote_access_settings_the_tray_is_as_before()
    {
        using var tray = new TrayMenuViewModel(_controller, _pause, ShellTestSupport.NewStartWithWindows(new FakeRunKey()));

        Assert.False(tray.IsRemoteAccessConfigured);
        Assert.False(tray.IsRemoteAccessOn);
        Assert.Equal("local-mcp: Running", tray.ToolTip);
        Assert.DoesNotContain(tray.BuildMenu(), i => i.Text.StartsWith("Remote access", StringComparison.Ordinal));
    }

    private sealed class FakePage : IRemoteAccessPage
    {
        public int Shown { get; private set; }

        public void Show() => Shown++;
    }
}
