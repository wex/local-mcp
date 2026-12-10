using LocalMcp.App.Features.Clients;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

public sealed class RemoteAccessViewModelTests : IDisposable
{
    private const string Url = "https://abc123-47822.euw.devtunnels.ms";

    private readonly InMemoryRemoteAccessSettings _settings = new();
    private readonly FakeTokenStore _tokens = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly PairingWindow _pairing;
    private readonly ClientConfigTests.FakeClipboard _clipboard = new();
    private readonly FakeConfirm _confirm = new();
    private readonly FakeProbe _probe = new();
    private readonly FakeNotice _notice = new();
    private readonly InMemoryProfileStore _profiles = new();
    private readonly InMemoryClientPolicyStore _policies = new();
    private readonly InMemoryOAuthClientStore _oauth = new();

    public RemoteAccessViewModelTests()
    {
        _pairing = new PairingWindow(_time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _pairing.Dispose();

    private RemoteAccessViewModel NewViewModel(bool withPolicies = true, bool withOAuth = true) => new(
        _settings, _tokens, _pairing, _clipboard, _confirm, _probe, _notice, _time,
        _profiles, withPolicies ? _policies : null, withOAuth ? _oauth : null);

    private async Task<RemoteAccessViewModel> LoadedAsync(bool withPolicies = true, bool withOAuth = true)
    {
        var vm = NewViewModel(withPolicies, withOAuth);
        await vm.LoadAsync();
        return vm;
    }

    private async Task SeedProfilesAsync(params string[] names)
    {
        foreach (var name in names)
        {
            await _profiles.SaveAsync(TestProfiles.Sqlite(name), Ct);
        }
    }

    // ---- Settings and the switch -------------------------------------------------------

    [Fact]
    public async Task Shows_the_defaults_off_on_port_47822_with_tunnel_commands_for_that_port()
    {
        using var vm = await LoadedAsync();

        Assert.False(vm.IsEnabled);
        Assert.Equal("Turn remote access on...", vm.ToggleText);
        Assert.Equal("47822", vm.PortText);
        Assert.Equal("30", vm.IdleMinutesText);
        Assert.Equal(string.Empty, vm.PublicUrlText);
        Assert.StartsWith("Off.", vm.StatusText, StringComparison.Ordinal);
        Assert.False(vm.HasPublicUrl);
        Assert.Equal(RemoteAccessViewModel.PlaceholderEndpoint, vm.EndpointUrl);
        Assert.False(vm.HasClients);

        Assert.Equal(3, vm.Tunnels.Count);
        Assert.StartsWith("Microsoft Dev Tunnels", vm.Tunnels[0].Name, StringComparison.Ordinal);
        Assert.Contains("devtunnel port create local-mcp -p 47822", vm.Tunnels[0].Commands, StringComparison.Ordinal);
        Assert.Contains("--allow-anonymous", vm.Tunnels[0].Commands, StringComparison.Ordinal);
        Assert.Contains("ngrok http 47822", vm.Tunnels[1].Commands, StringComparison.Ordinal);
        Assert.Contains("http://127.0.0.1:47822", vm.Tunnels[2].Commands, StringComparison.Ordinal);
        Assert.Contains("does not run a tunnel", RemoteSetupTexts.TunnelIntro, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_public_url_is_checked_while_typing_and_on_save()
    {
        using var vm = await LoadedAsync();

        vm.PublicUrlText = "http://abc.example.com";
        Assert.Contains("https://", vm.PublicUrlProblem, StringComparison.Ordinal);

        vm.PublicUrlText = "https://abc.example.com/mcp";
        Assert.NotNull(vm.PublicUrlProblem);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("without a path", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(_settings.Current.PublicBaseUrl);

        vm.PublicUrlText = " " + Url + "/ ";
        Assert.Null(vm.PublicUrlProblem);
        vm.HostRewritesText = "localhost:47822, localhost";
        vm.IdleMinutesText = "45";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.False(_settings.Current.Enabled);
        Assert.Equal(Url, _settings.Current.PublicBaseUrl);
        Assert.Equal(["localhost:47822", "localhost"], _settings.Current.AllowedHostRewrites);
        Assert.Equal(TimeSpan.FromMinutes(45), _settings.Current.IdleTimeout);
        Assert.Equal(Url + "/mcp", vm.EndpointUrl);
        Assert.True(vm.HasPublicUrl);
        Assert.All(vm.CloudClients, c => Assert.Contains(Url + "/mcp", c.Steps, StringComparison.Ordinal));
        Assert.Equal("Saved. Remote access is still off.", vm.InfoMessage);
    }

    [Theory]
    [InlineData("abc", "30", "", "whole number")]
    [InlineData("80", "30", "", "1024")]
    [InlineData("47821", "30", "", "local HTTP port")]
    [InlineData("47822", "0", "", "idle timeout")]
    [InlineData("47822", "30", "localhost, local_host", "'local_host'")]
    [InlineData("47822", "30", "localhost:47822/mcp", "localhost:47822/mcp")]
    public async Task Invalid_values_are_refused_with_the_reason(string port, string minutes, string rewrites, string expected)
    {
        using var vm = await LoadedAsync();
        vm.PublicUrlText = Url;
        vm.PortText = port;
        vm.IdleMinutesText = minutes;
        vm.HostRewritesText = rewrites;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Contains(expected, vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(_settings.Current.PublicBaseUrl);
    }

    [Fact]
    public async Task Turning_on_needs_a_public_url()
    {
        using var vm = await LoadedAsync();

        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Contains("public URL", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.False(_settings.Current.Enabled);
        Assert.Equal(0, _confirm.Asked);
    }

    [Fact]
    public async Task The_first_time_remote_access_is_turned_on_the_user_confirms_that_data_leaves_the_machine()
    {
        using var vm = await LoadedAsync();
        vm.PublicUrlText = Url;

        _confirm.Answer = false;
        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Equal(1, _confirm.Asked);
        Assert.Contains("vendor's cloud", _confirm.LastMessage, StringComparison.Ordinal);
        Assert.False(_settings.Current.Enabled);
        Assert.False(_notice.IsAcknowledged);
        Assert.Equal("Remote access stays off.", vm.InfoMessage);

        _confirm.Answer = true;
        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Equal(2, _confirm.Asked);
        Assert.True(_notice.IsAcknowledged);
        Assert.True(_settings.Current.Enabled);
        Assert.True(vm.IsEnabled);
        Assert.Equal("Turn remote access off", vm.ToggleText);
        Assert.StartsWith("On.", vm.StatusText, StringComparison.Ordinal);

        // Off and on again: no second confirmation.
        await vm.ToggleCommand.ExecuteAsync(null);
        await vm.ToggleCommand.ExecuteAsync(null);
        Assert.Equal(2, _confirm.Asked);
        Assert.True(_settings.Current.Enabled);
    }

    [Fact]
    public async Task Turning_off_is_immediate_closes_the_pairing_window_and_ignores_unsaved_edits()
    {
        _notice.IsAcknowledged = true;
        await _settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, Ct);
        using var vm = await LoadedAsync();
        Assert.True(vm.IsEnabled);
        vm.OpenPairingCommand.Execute(null);
        vm.PortText = "not a port";

        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.False(_settings.Current.Enabled);
        Assert.Equal(Url, _settings.Current.PublicBaseUrl);
        Assert.False(vm.IsEnabled);
        Assert.False(_pairing.IsOpen);
        Assert.False(vm.IsPairingOpen);
        Assert.Equal(0, _confirm.Asked);
        Assert.Contains("remote sessions ended", vm.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_made_elsewhere_such_as_the_tray_shows_at_once()
    {
        await _settings.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, Ct);
        using var vm = await LoadedAsync();
        vm.IdleMinutesText = "12";

        await _settings.SaveAsync(_settings.Current with { Enabled = false }, Ct);

        Assert.False(vm.IsEnabled);
        Assert.StartsWith("Off.", vm.StatusText, StringComparison.Ordinal);
        Assert.Equal("12", vm.IdleMinutesText);
    }

    [Fact]
    public async Task A_stored_file_problem_is_shown()
    {
        _settings.Problem = "The remote access settings file is damaged.";
        using var vm = await LoadedAsync();

        Assert.Equal("The remote access settings file is damaged.", vm.ErrorMessage);
    }

    // ---- Reachability ------------------------------------------------------------------

    [Fact]
    public async Task Reachability_check_asks_the_probe_with_the_typed_url_and_reports_the_answer()
    {
        using var vm = await LoadedAsync();

        await vm.CheckReachabilityCommand.ExecuteAsync(null);
        Assert.Equal("Enter the tunnel's public URL first.", vm.ReachabilityText);
        Assert.Empty(_probe.Checked);

        vm.PublicUrlText = Url + "/";
        _probe.Result = new ReachabilityResult(ReachabilityOutcome.ReachedOther, "The tunnel answered HTTP 502.");
        await vm.CheckReachabilityCommand.ExecuteAsync(null);

        Assert.Equal(new Uri(Url), Assert.Single(_probe.Checked));
        Assert.Equal(ReachabilityOutcome.ReachedOther, vm.Reachability);
        Assert.StartsWith("The tunnel answered HTTP 502.", vm.ReachabilityText, StringComparison.Ordinal);
        Assert.Contains("Remote access is off", vm.ReachabilityText, StringComparison.Ordinal);

        _probe.Result = new ReachabilityResult(ReachabilityOutcome.ReachedApp, "Reached local-mcp.");
        await vm.CheckReachabilityCommand.ExecuteAsync(null);
        Assert.Equal(ReachabilityOutcome.ReachedApp, vm.Reachability);
        Assert.Equal("Reached local-mcp.", vm.ReachabilityText);
    }

    // ---- Remote tokens -----------------------------------------------------------------

    [Fact]
    public async Task A_remote_token_is_created_as_remote_shown_once_and_listed_without_its_value()
    {
        using var vm = await LoadedAsync();

        vm.NewTokenLabel = " claude-ai ";
        await vm.CreateTokenCommand.ExecuteAsync(null);

        var token = Assert.Single(await _tokens.ListAsync(Ct));
        Assert.Equal(ClientTokenKind.Remote, token.Kind);
        Assert.True(vm.HasNewToken);
        Assert.Equal("claude-ai", vm.NewTokenFor);
        var value = vm.NewTokenValue!;
        Assert.Equal(_tokens.LastValue, value);
        Assert.Equal(string.Empty, vm.NewTokenLabel);
        Assert.Contains("not shown again", vm.ClientMessage, StringComparison.Ordinal);

        var row = Assert.Single(vm.Clients);
        Assert.Equal("claude-ai", row.Label);
        Assert.False(row.IsOAuth);
        Assert.Equal("Never", row.LastUsed);
        Assert.Equal("Read-only, no profiles, no shared folders.", row.PolicySummary);

        // The new client is selected, so its (empty) policy can be set right away.
        Assert.Same(row, vm.SelectedClient);
        Assert.NotNull(vm.PolicyEditor);

        vm.CopyNewTokenCommand.Execute(null);
        Assert.Equal(value, _clipboard.Text);

        vm.HideNewTokenCommand.Execute(null);
        Assert.False(vm.HasNewToken);
        Assert.Null(vm.NewTokenValue);
        Assert.All(vm.CloudClients, c => Assert.DoesNotContain(value, c.Steps, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Local_tokens_are_not_remote_clients_and_invalid_names_create_nothing()
    {
        await _tokens.CreateAsync("vscode", Ct);
        using var vm = await LoadedAsync();
        Assert.Empty(vm.Clients);

        vm.NewTokenLabel = "Claude AI";
        await vm.CreateTokenCommand.ExecuteAsync(null);

        Assert.True(vm.ClientMessageIsError);
        Assert.Contains("letters", vm.ClientMessage, StringComparison.Ordinal);
        Assert.False(vm.HasNewToken);
        Assert.Empty(vm.Clients);
    }

    [Fact]
    public async Task Revoking_asks_first_then_removes_the_token_and_its_policy()
    {
        using var vm = await LoadedAsync();
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var row = Assert.Single(vm.Clients);
        await _policies.SaveAsync(row.Id, new ClientPolicy { AllowedProfiles = ["shop"] }, Ct);

        _confirm.Answer = false;
        await vm.RevokeCommand.ExecuteAsync(vm.Clients[0]);
        Assert.Single(vm.Clients);
        Assert.Contains("claude-ai", _confirm.LastMessage, StringComparison.Ordinal);
        Assert.Equal(["shop"], _policies.Get(row.Id).AllowedProfiles);

        _confirm.Answer = true;
        await vm.RevokeCommand.ExecuteAsync(vm.Clients[0]);

        Assert.Empty(vm.Clients);
        Assert.Empty(await _tokens.ListAsync(Ct));
        Assert.Same(ClientPolicy.RemoteDefault, _policies.Get(row.Id));
        Assert.False(vm.HasNewToken);
        Assert.Null(vm.SelectedClient);
        Assert.Null(vm.PolicyEditor);
        Assert.Equal("'claude-ai' revoked.", vm.ClientMessage);
    }

    [Fact]
    public async Task OAuth_clients_are_listed_and_revoked_through_their_store()
    {
        var chatgpt = new OAuthClient(Guid.NewGuid(), "chatgpt", "ChatGPT", "chatgpt.com", DateTimeOffset.UnixEpoch, _time.GetUtcNow());
        _oauth.Add(chatgpt);
        using var vm = await LoadedAsync();

        var row = Assert.Single(vm.Clients);
        Assert.True(row.IsOAuth);
        Assert.Equal("OAuth", row.KindText);
        Assert.Contains("chatgpt.com", row.Detail, StringComparison.Ordinal);
        Assert.Contains("ChatGPT", row.Detail, StringComparison.Ordinal);
        Assert.NotEqual("Never", row.LastUsed);

        _confirm.Answer = true;
        await vm.RevokeCommand.ExecuteAsync(row);

        Assert.Empty(await _oauth.ListAsync(Ct));
        Assert.Empty(vm.Clients);
    }

    // ---- Policies ----------------------------------------------------------------------

    [Fact]
    public async Task A_policy_is_edited_and_saved_for_its_own_principal_only()
    {
        await SeedProfilesAsync("shop", "crm", "hr");
        using var vm = await LoadedAsync();
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var chatgpt = new OAuthClient(Guid.NewGuid(), "chatgpt", "ChatGPT", "chatgpt.com", DateTimeOffset.UnixEpoch, null);
        _oauth.Add(chatgpt);
        var claude = vm.Clients.Single(c => c.Label == "claude-ai");

        vm.EditPolicyCommand.Execute(claude);
        var editor = vm.PolicyEditor!;
        Assert.Equal(["crm", "hr", "shop"], editor.Profiles.Select(p => p.Name));
        Assert.All(editor.Profiles, p => Assert.False(p.IsAllowed));
        Assert.False(editor.ReadSharedFolders);
        Assert.Equal(string.Empty, editor.MaxRowsText);
        Assert.Equal("25", editor.TimeoutSecondsText);

        editor.Profiles.Single(p => p.Name == "shop").IsAllowed = true;
        editor.Profiles.Single(p => p.Name == "crm").IsAllowed = true;
        editor.ReadSharedFolders = true;
        editor.MaxRowsText = "200";
        editor.MaxBytesText = "1000000";
        editor.TimeoutSecondsText = "20";
        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.False(vm.PolicyMessageIsError);
        var saved = _policies.Get(claude.Id);
        Assert.Equal(["crm", "shop"], saved.AllowedProfiles);
        Assert.True(saved.ReadSharedFolders);
        Assert.False(saved.AllowWrites);
        Assert.Equal(200, saved.MaxRows);
        Assert.Equal(1_000_000, saved.MaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(20), saved.Timeout);
        Assert.Same(ClientPolicy.RemoteDefault, _policies.Get(chatgpt.Id));
        Assert.Equal("Read-only, profiles: crm, shop, reads shared folders.", vm.Clients.Single(c => c.Id == claude.Id).PolicySummary);

        // With writes on, the summary says so (WP 7A).
        vm.PolicyEditor!.AllowWrites = true;
        await vm.SavePolicyCommand.ExecuteAsync(null);
        Assert.True(_policies.Get(claude.Id).AllowWrites);
        Assert.Equal("Writes allowed (each one asks), profiles: crm, shop, reads shared folders.", vm.Clients.Single(c => c.Id == claude.Id).PolicySummary);

        // The other client shows its own (default) policy.
        vm.EditPolicyCommand.Execute(vm.Clients.Single(c => c.Id == chatgpt.Id));
        Assert.All(vm.PolicyEditor!.Profiles, p => Assert.False(p.IsAllowed));

        // And back: the saved values.
        vm.EditPolicyCommand.Execute(vm.Clients.Single(c => c.Id == claude.Id));
        Assert.Equal("200", vm.PolicyEditor!.MaxRowsText);
        Assert.True(vm.PolicyEditor.Profiles.Single(p => p.Name == "shop").IsAllowed);
    }

    [Fact]
    public async Task Invalid_caps_are_refused_and_nothing_is_saved()
    {
        using var vm = await LoadedAsync();
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var id = vm.SelectedClient!.Id;

        vm.PolicyEditor!.MaxRowsText = "-5";
        await vm.SavePolicyCommand.ExecuteAsync(null);

        Assert.True(vm.PolicyMessageIsError);
        Assert.Contains("rows", vm.PolicyMessage, StringComparison.Ordinal);
        Assert.Same(ClientPolicy.RemoteDefault, _policies.Get(id));
    }

    [Fact]
    public async Task A_list_refresh_keeps_the_edits_in_progress()
    {
        await SeedProfilesAsync("shop");
        using var vm = await LoadedAsync();
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);
        var editor = vm.PolicyEditor!;
        editor.Profiles[0].IsAllowed = true;

        _tokens.Touch(vm.SelectedClient!.Id, _time.GetUtcNow());

        Assert.NotEqual("Never", vm.Clients[0].LastUsed);
        Assert.Same(editor, vm.PolicyEditor);
        Assert.True(vm.PolicyEditor!.Profiles[0].IsAllowed);
    }

    [Fact]
    public async Task Without_the_policy_and_OAuth_stores_the_section_still_works()
    {
        using var vm = await LoadedAsync(withPolicies: false, withOAuth: false);

        Assert.False(vm.HasPolicyStore);
        Assert.False(vm.HasOAuth);
        vm.NewTokenLabel = "claude-ai";
        await vm.CreateTokenCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.Clients);
        Assert.Equal(string.Empty, row.PolicySummary);
        vm.EditPolicyCommand.Execute(row);
        Assert.Null(vm.PolicyEditor);

        _confirm.Answer = true;
        await vm.RevokeCommand.ExecuteAsync(row);
        Assert.Empty(vm.Clients);
    }

    // ---- Pairing -----------------------------------------------------------------------

    [Fact]
    public async Task The_pairing_window_counts_down_and_can_be_cancelled()
    {
        using var vm = await LoadedAsync();
        Assert.False(vm.IsPairingOpen);
        Assert.Equal(string.Empty, vm.PairingCountdown);

        vm.OpenPairingCommand.Execute(null);
        Assert.True(_pairing.IsOpen);
        Assert.True(vm.IsPairingOpen);
        Assert.Equal("10:00", vm.PairingCountdown);

        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("8:59", vm.PairingCountdown);

        vm.CancelPairingCommand.Execute(null);
        Assert.False(_pairing.IsOpen);
        Assert.False(vm.IsPairingOpen);
        Assert.Equal(string.Empty, vm.PairingCountdown);

        // The countdown timer is gone with the window.
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(string.Empty, vm.PairingCountdown);
    }

    [Fact]
    public async Task The_pairing_window_closes_by_itself_after_ten_minutes()
    {
        using var vm = await LoadedAsync();
        vm.OpenPairingCommand.Execute(null);

        _time.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.Equal("0:01", vm.PairingCountdown);
        Assert.True(vm.IsPairingOpen);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(vm.IsPairingOpen);
        Assert.Equal(string.Empty, vm.PairingCountdown);
    }

    [Fact]
    public async Task Disposing_stops_following_the_stores()
    {
        var vm = await LoadedAsync();
        vm.Dispose();

        await _tokens.CreateAsync("late", ClientTokenKind.Remote, Ct);
        _pairing.Open(TimeSpan.FromMinutes(1));

        Assert.Empty(vm.Clients);
        Assert.False(vm.IsPairingOpen);
    }

    // ---- Texts -------------------------------------------------------------------------

    [Fact]
    public void Client_setup_covers_Claude_ChatGPT_and_Copilot_Studio_as_untested()
    {
        var clients = RemoteSetupTexts.Clients("https://x.example.com/mcp");

        Assert.Equal(["Claude.ai", "ChatGPT", "Microsoft Copilot Studio (untested)"], clients.Select(c => c.Name));
        Assert.Contains("Authorization: Bearer <token>", clients[0].Steps, StringComparison.Ordinal);
        Assert.Contains("Connect a client", clients[0].Steps, StringComparison.Ordinal);
        Assert.Contains("OAuth", clients[1].Steps, StringComparison.Ordinal);
        Assert.Contains("10 minutes", clients[1].Steps, StringComparison.Ordinal);
        Assert.Contains("X-Api-Key", clients[2].Steps, StringComparison.Ordinal);
    }
}
