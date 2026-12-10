using LocalMcp.App.Features.Clients;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>The "Advanced" lockout values and the OAuth redirect hosts of the Clients page (PLAN 7e).</summary>
public sealed class RemoteAccessAdvancedViewModelTests : IDisposable
{
    private const string Url = "https://my-tunnel.example.com";

    private readonly InMemoryRemoteAccessSettings _settings = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly PairingWindow _pairing;

    public RemoteAccessAdvancedViewModelTests()
    {
        _pairing = new PairingWindow(_time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _pairing.Dispose();

    private RemoteAccessAdvancedViewModel NewViewModel() => new(_settings);

    // ---- Lockout --------------------------------------------------------------------------

    [Fact]
    public void Shows_the_stored_lockout_values_in_seconds_and_minutes()
    {
        var vm = NewViewModel();

        Assert.Equal("10", vm.MaxFailedAuthText);
        Assert.Equal("60", vm.FailedAuthWindowSecondsText);
        Assert.Equal("5", vm.LockMinutesText);
        Assert.Equal("Defaults: 10 failed sign-ins within 60 seconds lock the listener for 5 minutes.", RemoteAccessAdvancedViewModel.LockoutDefaultsText);
    }

    [Fact]
    public async Task Saving_the_lockout_keeps_every_other_setting()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url, Port = 50000, ExtraRedirectHosts = ["login.example.com"] }, Ct);
        var vm = NewViewModel();
        vm.MaxFailedAuthText = " 25 ";
        vm.FailedAuthWindowSecondsText = "90";
        vm.LockMinutesText = "15";

        await vm.SaveLockoutCommand.ExecuteAsync(null);

        Assert.False(vm.LockoutMessageIsError);
        Assert.Equal("Saved. The new limits apply at once; remote sessions continue.", vm.LockoutMessage);
        var stored = _settings.Current;
        Assert.Equal(25, stored.MaxFailedAuth);
        Assert.Equal(TimeSpan.FromSeconds(90), stored.FailedAuthWindow);
        Assert.Equal(TimeSpan.FromMinutes(15), stored.LockDuration);
        Assert.True(stored.Enabled);
        Assert.Equal(50000, stored.Port);
        Assert.Equal(Url, stored.PublicBaseUrl);
        Assert.Equal(["login.example.com"], stored.ExtraRedirectHosts);
        Assert.Equal("25", vm.MaxFailedAuthText);
    }

    [Theory]
    [InlineData("2", "60", "5", "The number of failed sign-ins must be a whole number from 3 to 1000.")]
    [InlineData("1001", "60", "5", "The number of failed sign-ins must be a whole number from 3 to 1000.")]
    [InlineData("ten", "60", "5", "The number of failed sign-ins must be a whole number from 3 to 1000.")]
    [InlineData("10", "9", "5", "The counting period must be a whole number of seconds from 10 to 3600.")]
    [InlineData("10", "3601", "5", "The counting period must be a whole number of seconds from 10 to 3600.")]
    [InlineData("10", "1.5", "5", "The counting period must be a whole number of seconds from 10 to 3600.")]
    [InlineData("10", "60", "0", "The lock must last a whole number of minutes from 1 to 1440.")]
    [InlineData("10", "60", "1441", "The lock must last a whole number of minutes from 1 to 1440.")]
    [InlineData("10", "60", "", "The lock must last a whole number of minutes from 1 to 1440.")]
    public async Task Invalid_lockout_values_are_explained_and_not_saved(string max, string window, string lockMinutes, string message)
    {
        var vm = NewViewModel();
        vm.MaxFailedAuthText = max;
        vm.FailedAuthWindowSecondsText = window;
        vm.LockMinutesText = lockMinutes;

        await vm.SaveLockoutCommand.ExecuteAsync(null);

        Assert.True(vm.LockoutMessageIsError);
        Assert.Equal(message, vm.LockoutMessage);
        Assert.Equal(RemoteAccessOptions.DefaultMaxFailedAuth, _settings.Current.MaxFailedAuth);
        Assert.Equal(RemoteAccessOptions.DefaultFailedAuthWindow, _settings.Current.FailedAuthWindow);
        Assert.Equal(RemoteAccessOptions.DefaultLockDuration, _settings.Current.LockDuration);
    }

    [Fact]
    public async Task Every_problem_is_listed_at_once()
    {
        var vm = NewViewModel();
        vm.MaxFailedAuthText = "1";
        vm.FailedAuthWindowSecondsText = "1";
        vm.LockMinutesText = "0";

        await vm.SaveLockoutCommand.ExecuteAsync(null);

        Assert.Contains("failed sign-ins", vm.LockoutMessage, StringComparison.Ordinal);
        Assert.Contains("counting period", vm.LockoutMessage, StringComparison.Ordinal);
        Assert.Contains("The lock must last", vm.LockoutMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_defaults_fills_the_fields_and_saving_stores_them()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { MaxFailedAuth = 50, LockDuration = TimeSpan.FromHours(1) }, Ct);
        var vm = NewViewModel();

        vm.RestoreLockoutDefaultsCommand.Execute(null);
        Assert.Equal(50, _settings.Current.MaxFailedAuth);
        await vm.SaveLockoutCommand.ExecuteAsync(null);

        Assert.Equal(10, _settings.Current.MaxFailedAuth);
        Assert.Equal(TimeSpan.FromMinutes(5), _settings.Current.LockDuration);
    }

    [Fact]
    public async Task Stored_changes_from_elsewhere_refresh_the_fields_unless_they_are_being_edited()
    {
        var vm = NewViewModel();
        await _settings.SaveAsync(new RemoteAccessOptions { MaxFailedAuth = 20 }, Ct);
        vm.OnStoredChanged(_settings.Current);
        Assert.Equal("20", vm.MaxFailedAuthText);

        vm.MaxFailedAuthText = "30";
        await _settings.SaveAsync(new RemoteAccessOptions { MaxFailedAuth = 40 }, Ct);
        vm.OnStoredChanged(_settings.Current);
        Assert.Equal("30", vm.MaxFailedAuthText);
    }

    // ---- Host rewrites (PLAN 7f: moved under Advanced) ------------------------------------

    [Fact]
    public async Task Shows_the_stored_host_rewrites_and_saving_them_keeps_every_other_setting()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { PublicBaseUrl = Url, Port = 50000, MaxFailedAuth = 7, AllowedHostRewrites = ["localhost:50000"], ExtraRedirectHosts = ["login.example.com"] }, Ct);
        var vm = NewViewModel();
        Assert.Equal("localhost:50000", vm.HostRewritesText);

        vm.HostRewritesText = " localhost:50000, localhost;LOCALHOST [::1]:50000\n";
        await vm.SaveHostRewritesCommand.ExecuteAsync(null);

        Assert.False(vm.HostRewritesMessageIsError);
        Assert.Equal("Saved.", vm.HostRewritesMessage);
        var stored = _settings.Current;
        Assert.Equal(["localhost:50000", "localhost", "[::1]:50000"], stored.AllowedHostRewrites);
        Assert.Equal("localhost:50000, localhost, [::1]:50000", vm.HostRewritesText);
        Assert.False(stored.Enabled);
        Assert.Equal(50000, stored.Port);
        Assert.Equal(Url, stored.PublicBaseUrl);
        Assert.Equal(7, stored.MaxFailedAuth);
        Assert.Equal(["login.example.com"], stored.ExtraRedirectHosts);
    }

    [Fact]
    public async Task Changing_the_host_rewrites_while_remote_access_is_on_says_the_sessions_end()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, Ct);
        var vm = NewViewModel();

        vm.HostRewritesText = "localhost:47822";
        await vm.SaveHostRewritesCommand.ExecuteAsync(null);
        Assert.Equal("Saved. The remote listener restarts with them, which ends the open remote sessions.", vm.HostRewritesMessage);
        Assert.True(_settings.Current.Enabled);
        Assert.Equal(["localhost:47822"], _settings.Current.AllowedHostRewrites);

        // Saved again unchanged: nothing restarts.
        await vm.SaveHostRewritesCommand.ExecuteAsync(null);
        Assert.Equal("Saved.", vm.HostRewritesMessage);
    }

    [Theory]
    [InlineData("localhost, local_host", "'local_host' is not a host name with an optional port, such as localhost:47822.")]
    [InlineData("localhost:47822/mcp", "'localhost:47822/mcp' is not a host name with an optional port, such as localhost:47822.")]
    [InlineData("https://my-tunnel.example.com", "'https://my-tunnel.example.com' is not a host name with an optional port, such as localhost:47822.")]
    public async Task Invalid_host_rewrites_are_explained_and_not_saved(string typed, string message)
    {
        await _settings.SaveAsync(new RemoteAccessOptions { AllowedHostRewrites = ["localhost:47822"] }, Ct);
        var vm = NewViewModel();
        vm.HostRewritesText = typed;

        await vm.SaveHostRewritesCommand.ExecuteAsync(null);

        Assert.True(vm.HostRewritesMessageIsError);
        Assert.Equal(message, vm.HostRewritesMessage);
        Assert.Equal(["localhost:47822"], _settings.Current.AllowedHostRewrites);
        Assert.Equal(typed, vm.HostRewritesText);
    }

    [Fact]
    public async Task Emptying_the_host_rewrites_removes_them()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { AllowedHostRewrites = ["localhost:47822"] }, Ct);
        var vm = NewViewModel();
        vm.HostRewritesText = "  ";

        await vm.SaveHostRewritesCommand.ExecuteAsync(null);

        Assert.Empty(_settings.Current.AllowedHostRewrites);
        Assert.Equal(string.Empty, vm.HostRewritesText);
    }

    [Fact]
    public async Task Stored_host_rewrites_from_elsewhere_refresh_the_field_unless_it_is_being_edited()
    {
        var vm = NewViewModel();
        await _settings.SaveAsync(new RemoteAccessOptions { AllowedHostRewrites = ["localhost"] }, Ct);
        vm.OnStoredChanged(_settings.Current);
        Assert.Equal("localhost", vm.HostRewritesText);

        vm.HostRewritesText = "localhost, localhost:47822";
        await _settings.SaveAsync(new RemoteAccessOptions { AllowedHostRewrites = ["[::1]"] }, Ct);
        vm.OnStoredChanged(_settings.Current);
        Assert.Equal("localhost, localhost:47822", vm.HostRewritesText);
    }

    [Fact]
    public async Task The_host_rewrites_speak_finnish_under_a_finnish_ui()
    {
        using var _ = UiCulture.Use("fi-FI");
        await _settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, Ct);
        var vm = NewViewModel();

        vm.HostRewritesText = "local_host";
        await vm.SaveHostRewritesCommand.ExecuteAsync(null);
        Assert.Equal("'local_host' ei ole palvelimen nimi ja valinnainen portti, kuten localhost:47822.", vm.HostRewritesMessage);

        vm.HostRewritesText = "localhost:47822";
        await vm.SaveHostRewritesCommand.ExecuteAsync(null);
        Assert.Equal("Tallennettu. Etäkuuntelija käynnistyy uudelleen niiden kanssa, joten avoimet etäistunnot päättyvät.", vm.HostRewritesMessage);
    }

    // ---- Redirect hosts -------------------------------------------------------------------

    [Fact]
    public void Microsoft_hosts_are_offered_off_by_default_next_to_the_built_in_ones()
    {
        var vm = NewViewModel();

        Assert.Equal("chatgpt.com, claude.ai, claude.com", RemoteAccessAdvancedViewModel.BuiltInHostsText);
        Assert.Equal(["global.consent.azure-apim.net", "teams.microsoft.com"], vm.MicrosoftHosts.Select(h => h.Host));
        Assert.All(vm.MicrosoftHosts, h => Assert.False(h.IsSelected));
        Assert.Equal("Copilot Studio and Power Platform custom connectors", vm.MicrosoftHosts[0].Product);
        Assert.Equal("Microsoft 365 Copilot agents (Teams developer portal)", vm.MicrosoftHosts[1].Product);
        Assert.Equal("Redirect URI: https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect", vm.MicrosoftHosts[1].RedirectUriText);
        Assert.StartsWith("Documented at https://learn.microsoft.com/", vm.MicrosoftHosts[1].DocumentationText, StringComparison.Ordinal);
        Assert.Empty(vm.OwnHosts);
        Assert.False(vm.HasOwnHosts);
        Assert.False(vm.HasUnsavedHosts);
    }

    [Fact]
    public async Task Ticking_a_microsoft_host_and_adding_own_hosts_saves_them_all_and_keeps_the_rest()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url, MaxFailedAuth = 7 }, Ct);
        var vm = NewViewModel();

        vm.MicrosoftHosts[1].IsSelected = true;
        Assert.True(vm.HasUnsavedHosts);
        vm.NewHostText = "  Login.Example.com ";
        vm.AddHostCommand.Execute(null);
        vm.NewHostText = "https://auth.example.org/oauth/callback";
        vm.AddHostCommand.Execute(null);

        Assert.Equal(["login.example.com", "auth.example.org"], vm.OwnHosts);
        Assert.True(vm.HasOwnHosts);
        Assert.Equal(string.Empty, vm.NewHostText);
        Assert.Empty(_settings.Current.ExtraRedirectHosts); // not saved yet

        await vm.SaveRedirectHostsCommand.ExecuteAsync(null);

        Assert.False(vm.HostsMessageIsError);
        Assert.Equal("Saved. Clients that return to these hosts can ask to connect.", vm.HostsMessage);
        Assert.False(vm.HasUnsavedHosts);
        Assert.Equal(["teams.microsoft.com", "login.example.com", "auth.example.org"], _settings.Current.ExtraRedirectHosts);
        Assert.True(_settings.Current.Enabled);
        Assert.Equal(7, _settings.Current.MaxFailedAuth);

        // A new view of the stored settings puts each host where it belongs.
        var reopened = NewViewModel();
        Assert.True(reopened.MicrosoftHosts[1].IsSelected);
        Assert.False(reopened.MicrosoftHosts[0].IsSelected);
        Assert.Equal(["login.example.com", "auth.example.org"], reopened.OwnHosts);
    }

    [Fact]
    public async Task Removing_a_host_and_unticking_one_says_their_clients_stop_at_the_next_sign_in()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { ExtraRedirectHosts = ["global.consent.azure-apim.net", "login.example.com"] }, Ct);
        var vm = NewViewModel();
        Assert.True(vm.MicrosoftHosts[0].IsSelected);

        vm.RemoveHostCommand.Execute("login.example.com");
        vm.MicrosoftHosts[0].IsSelected = false;
        await vm.SaveRedirectHostsCommand.ExecuteAsync(null);

        Assert.Empty(_settings.Current.ExtraRedirectHosts);
        Assert.StartsWith("Saved. Clients of the hosts you removed are refused at their next sign-in", vm.HostsMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "Enter a host name, such as login.example.com.")]
    [InlineData("*.example.com", "'*.example.com' is not a host name local-mcp can send codes to.")]
    [InlineData("localhost", "'localhost' is not a host name local-mcp can send codes to.")]
    [InlineData("192.168.1.10", "'192.168.1.10' is not a host name local-mcp can send codes to.")]
    [InlineData("http://login.example.com/cb", "'http://login.example.com/cb' is not a host name local-mcp can send codes to.")]
    [InlineData("https://login.example.com:8443/cb", "'https://login.example.com:8443/cb' is not a host name local-mcp can send codes to.")]
    [InlineData("login.example.com:443", "'login.example.com:443' is not a host name local-mcp can send codes to.")]
    [InlineData("claude.ai", "claude.ai is built in and always allowed.")]
    [InlineData("TEAMS.microsoft.com", "teams.microsoft.com is in Microsoft's list above: tick it there.")]
    [InlineData("existing.example.com", "existing.example.com is already on the list.")]
    public async Task A_host_that_cannot_be_added_is_explained(string typed, string message)
    {
        await _settings.SaveAsync(new RemoteAccessOptions { ExtraRedirectHosts = ["existing.example.com"] }, Ct);
        var vm = NewViewModel();
        vm.NewHostText = typed;

        vm.AddHostCommand.Execute(null);

        Assert.True(vm.HostsMessageIsError);
        Assert.StartsWith(message, vm.HostsMessage, StringComparison.Ordinal);
        Assert.Equal(["existing.example.com"], vm.OwnHosts);
        Assert.Equal(typed, vm.NewHostText);
        Assert.False(vm.HasUnsavedHosts);
    }

    [Fact]
    public void At_most_twenty_extra_hosts_can_be_listed()
    {
        var vm = NewViewModel();
        vm.MicrosoftHosts[0].IsSelected = true;
        for (var i = 0; i < RemoteAccessOptions.MaxExtraRedirectHosts - 1; i++)
        {
            vm.NewHostText = $"h{i}.example.com";
            vm.AddHostCommand.Execute(null);
        }

        vm.NewHostText = "one-more.example.com";
        vm.AddHostCommand.Execute(null);

        Assert.Equal(RemoteAccessOptions.MaxExtraRedirectHosts - 1, vm.OwnHosts.Count);
        Assert.Equal("At most 20 extra hosts can be allowed.", vm.HostsMessage);
    }

    [Fact]
    public async Task Unsaved_host_edits_survive_a_change_stored_elsewhere()
    {
        var vm = NewViewModel();
        vm.NewHostText = "login.example.com";
        vm.AddHostCommand.Execute(null);

        await _settings.SaveAsync(new RemoteAccessOptions { PublicBaseUrl = Url }, Ct);
        vm.OnStoredChanged(_settings.Current);

        Assert.Equal(["login.example.com"], vm.OwnHosts);
        Assert.True(vm.HasUnsavedHosts);
    }

    [Fact]
    public async Task A_failed_save_shows_the_reason_and_keeps_the_edits()
    {
        var settings = new FailingRemoteAccessSettings();
        var vm = new RemoteAccessAdvancedViewModel(settings);
        vm.NewHostText = "login.example.com";
        vm.AddHostCommand.Execute(null);

        vm.HostRewritesText = "localhost:47822";
        await vm.SaveRedirectHostsCommand.ExecuteAsync(null);
        await vm.SaveLockoutCommand.ExecuteAsync(null);
        await vm.SaveHostRewritesCommand.ExecuteAsync(null);

        Assert.True(vm.HostsMessageIsError);
        Assert.Equal("The settings file is locked.", vm.HostsMessage);
        Assert.True(vm.HasUnsavedHosts);
        Assert.Equal(["login.example.com"], vm.OwnHosts);
        Assert.True(vm.LockoutMessageIsError);
        Assert.Equal("The settings file is locked.", vm.LockoutMessage);
        Assert.True(vm.HostRewritesMessageIsError);
        Assert.Equal("The settings file is locked.", vm.HostRewritesMessage);
        Assert.Equal("localhost:47822", vm.HostRewritesText);
    }

    // ---- The remote section keeps them -------------------------------------------------------

    [Fact]
    public async Task Saving_the_main_remote_settings_keeps_the_lockout_the_host_rewrites_and_the_hosts()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { PublicBaseUrl = Url, MaxFailedAuth = 33, AllowedHostRewrites = ["localhost:47822"], ExtraRedirectHosts = ["login.example.com"] }, Ct);
        using var vm = new RemoteAccessViewModel(
            _settings, new FakeTokenStore(), _pairing, new ClientConfigTests.FakeClipboard(), new FakeConfirm { Answer = true }, new FakeProbe(), new FakeNotice { IsAcknowledged = true }, _time);
        await vm.LoadAsync();
        Assert.Equal("33", vm.Advanced.MaxFailedAuthText);
        Assert.Equal(["login.example.com"], vm.Advanced.OwnHosts);
        Assert.Equal("localhost:47822", vm.Advanced.HostRewritesText);

        vm.IdleMinutesText = "45";
        await vm.SaveCommand.ExecuteAsync(null);
        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.True(_settings.Current.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(45), _settings.Current.IdleTimeout);
        Assert.Equal(33, _settings.Current.MaxFailedAuth);
        Assert.Equal(["localhost:47822"], _settings.Current.AllowedHostRewrites);
        Assert.Equal(["login.example.com"], _settings.Current.ExtraRedirectHosts);

        // And a change saved elsewhere reaches the advanced part.
        await _settings.SaveAsync(_settings.Current with { MaxFailedAuth = 12, AllowedHostRewrites = ["localhost"] }, Ct);
        Assert.Equal("12", vm.Advanced.MaxFailedAuthText);
        Assert.Equal("localhost", vm.Advanced.HostRewritesText);
    }

    // ---- Consent dialog ----------------------------------------------------------------------

    [Theory]
    [InlineData("chatgpt.com", false)]
    [InlineData("claude.ai", false)]
    [InlineData("claude.com", false)]
    [InlineData("teams.microsoft.com", true)]
    [InlineData("login.example.com", true)]
    public void The_consent_dialog_marks_a_redirect_host_that_is_not_built_in(string redirectHost, bool notice)
    {
        var prompt = new ConsentPromptViewModel(new ConsentRequest("Agent", "id", redirectHost, "K7Q"), [], DateTimeOffset.UnixEpoch);

        Assert.Equal(notice, prompt.IsExtraRedirectHost);
        Assert.StartsWith(redirectHost + " is not one of the hosts built into local-mcp", prompt.ExtraRedirectHostNotice, StringComparison.Ordinal);
    }

    private sealed class FailingRemoteAccessSettings : IRemoteAccessSettings
    {
        public RemoteAccessOptions Current { get; } = new();

        public string? Problem => null;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task SaveAsync(RemoteAccessOptions options, CancellationToken cancellationToken = default) =>
            throw new LocalMcpException(ErrorCode.Internal, "The settings file is locked.");
    }
}
