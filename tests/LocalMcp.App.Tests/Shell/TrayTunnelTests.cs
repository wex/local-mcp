using LocalMcp.App.Shell;
using LocalMcp.App.Tests.Features.Tunnel;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Shell;

/// <summary>The tunnel's status in the tray menu (decision 0002, 4; WP 6E).</summary>
public sealed class TrayTunnelTests : IDisposable
{
    private const string Url = "https://quiet-fox.ngrok-free.app";

    private readonly PauseState _state = new();
    private readonly PauseSwitchViewModel _pause;
    private readonly InMemoryRemoteAccessSettings _remote = new();
    private readonly FakeTunnelService _tunnel = new();
    private readonly TrayMenuViewModel _tray;

    public TrayTunnelTests()
    {
        _pause = new PauseSwitchViewModel(_state);
        _tray = new TrayMenuViewModel(
            new ShellController(ShellTestSupport.NewSettingsStore()),
            _pause,
            ShellTestSupport.NewStartWithWindows(new FakeRunKey()),
            _remote,
            tunnel: _tunnel);
    }

    public void Dispose()
    {
        _tray.Dispose();
        _pause.Dispose();
        _state.Dispose();
    }

    private async Task GoOnlineAsync()
    {
        await _remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, TestContext.Current.CancellationToken);
        _tunnel.Set(new TunnelStatus(TunnelState.Online, TunnelProvider.Ngrok) { PublicUrl = Url, OnlineSince = DateTimeOffset.Now });
    }

    [Fact]
    public void A_manual_tunnel_adds_no_line()
    {
        Assert.Null(_tray.TunnelText);
        Assert.DoesNotContain(_tray.BuildMenu(), i => i.IsInfo);
    }

    [Fact]
    public async Task The_menu_shows_the_tunnel_status_greyed_under_remote_access()
    {
        await GoOnlineAsync();

        var menu = _tray.BuildMenu();
        var remote = menu.ToList().FindIndex(i => i.Text == TrayMenuViewModel.RemoteAccessText);
        var line = menu[remote + 1];
        Assert.True(line.IsInfo);
        Assert.Null(line.Command);
        Assert.StartsWith($"Tunnel: Online at {Url} since ", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_tunnel_line_is_in_finnish_under_a_finnish_ui()
    {
        using var _ = UiCulture.Use("fi-FI");
        await GoOnlineAsync();

        Assert.StartsWith($"Tunneli: Yhteydessä osoitteessa {Url} alkaen ", _tray.TunnelText, StringComparison.Ordinal);

        _tunnel.Set(new TunnelStatus(TunnelState.Error, TunnelProvider.Ngrok) { Problem = TunnelProblem.BadToken });
        Assert.StartsWith("Tunneli: ", _tray.TunnelText, StringComparison.Ordinal);
        Assert.DoesNotContain("token", _tray.TunnelText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_status_change_redraws_the_icon()
    {
        var raised = 0;
        _tray.AppearanceChanged += (_, _) => raised++;

        _tunnel.Set(new TunnelStatus(TunnelState.Starting, TunnelProvider.Ngrok));

        Assert.Equal(1, raised);
        Assert.Equal("Tunnel: Starting...", _tray.TunnelText);
    }
}
