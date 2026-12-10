using LocalMcp.App.Features.Clients;
using LocalMcp.App.Tests.Features.Tunnel;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>The remote access section with the tunnel local-mcp runs (WP 6E) and in Finnish.</summary>
public sealed class RemoteAccessTunnelTests : IDisposable
{
    private const string Url = "https://quiet-fox.ngrok-free.app";

    private readonly InMemoryRemoteAccessSettings _settings = new();
    private readonly FakeTokenStore _tokens = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly PairingWindow _pairing;
    private readonly FakeConfirm _confirm = new();
    private readonly FakeNotice _notice = new() { IsAcknowledged = true };
    private readonly FakeTunnelSettings _tunnelSettings = new();
    private readonly FakeTunnelService _tunnel = new();

    public RemoteAccessTunnelTests()
    {
        _pairing = new PairingWindow(_time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _pairing.Dispose();

    private async Task<RemoteAccessViewModel> LoadedAsync(bool withTunnel = true)
    {
        var vm = new RemoteAccessViewModel(
            _settings, _tokens, _pairing, new ClientConfigTests.FakeClipboard(), _confirm, new FakeProbe(), _notice, _time,
            tunnelSettings: withTunnel ? _tunnelSettings : null,
            tunnel: withTunnel ? _tunnel : null);
        await vm.LoadAsync();
        return vm;
    }

    [Fact]
    public async Task The_url_field_follows_the_url_the_tunnel_stores()
    {
        using var vm = await LoadedAsync();
        Assert.Equal(string.Empty, vm.PublicUrlText);

        // The tunnel learned its URL and stored it (TunnelManager does this when none is stored).
        await _settings.SaveAsync(_settings.Current with { PublicBaseUrl = Url }, Ct);

        Assert.Equal(Url, vm.PublicUrlText);
        Assert.Equal(Url + "/mcp", vm.EndpointUrl);

        // Accepting a changed URL replaces it again.
        await _settings.SaveAsync(_settings.Current with { PublicBaseUrl = "https://other.ngrok-free.app" }, Ct);
        Assert.Equal("https://other.ngrok-free.app", vm.PublicUrlText);
    }

    [Fact]
    public async Task A_url_the_user_is_editing_is_not_replaced()
    {
        using var vm = await LoadedAsync();
        vm.PublicUrlText = "https://typing.example.com";

        await _settings.SaveAsync(_settings.Current with { PublicBaseUrl = Url }, Ct);

        Assert.Equal("https://typing.example.com", vm.PublicUrlText);
        Assert.Equal(Url + "/mcp", vm.EndpointUrl);
    }

    [Fact]
    public async Task The_manual_guides_follow_the_tunnel_provider()
    {
        using var vm = await LoadedAsync();
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.True(vm.ShowManualTunnelGuides);

        await _tunnelSettings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Cloudflare }, Ct);

        Assert.False(vm.ShowManualTunnelGuides);
        Assert.Contains(nameof(RemoteAccessViewModel.ShowManualTunnelGuides), changes);

        using var without = await LoadedAsync(withTunnel: false);
        Assert.True(without.ShowManualTunnelGuides);
    }

    [Fact]
    public async Task Turning_on_without_a_url_starts_the_tunnel_to_learn_it()
    {
        await _tunnelSettings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok }, Ct);
        using var vm = await LoadedAsync();

        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Equal(["start"], _tunnel.Calls);
        Assert.False(_settings.Current.Enabled);
        Assert.Null(vm.ErrorMessage);
        Assert.Contains("learn its public URL", vm.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Turning_on_without_a_url_and_a_manual_tunnel_still_asks_for_the_url()
    {
        using var vm = await LoadedAsync();

        await vm.ToggleCommand.ExecuteAsync(null);

        Assert.Empty(_tunnel.Calls);
        Assert.Equal("Enter the tunnel's public URL before turning remote access on.", vm.ErrorMessage);
    }

    [Fact]
    public async Task The_section_speaks_finnish_under_a_finnish_ui()
    {
        using var _ = UiCulture.Use("fi-FI");
        using var vm = await LoadedAsync(withTunnel: false);

        Assert.Equal("Kytke etäyhteys päälle...", vm.ToggleText);
        Assert.StartsWith("Pois päältä.", vm.StatusText, StringComparison.Ordinal);
        Assert.Equal(["ngrok", "Cloudflare Tunnel"], vm.Tunnels.Select(t => t.Name));
        Assert.Contains("ngrok http 47822", vm.Tunnels[0].Commands, StringComparison.Ordinal);
        Assert.EndsWith("lisää localhost:47822 Host-uudelleenkirjoituksiin Lisäasetukset-kohdassa.", vm.Tunnels[0].Notes, StringComparison.Ordinal);
        Assert.StartsWith("Lisää Claude.ai:ssa mukautettu liitin", vm.CloudClients[0].Steps, StringComparison.Ordinal);

        vm.PublicUrlText = "http://abc.example.com";
        Assert.StartsWith("Julkisen osoitteen on oltava https://-osoite", vm.PublicUrlProblem, StringComparison.Ordinal);

        vm.PublicUrlText = Url;
        vm.PortText = "80";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Portin on oltava väliltä 1024–65535.", vm.ErrorMessage);

        vm.PortText = "47822";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Tallennettu. Etäyhteys on edelleen pois päältä.", vm.InfoMessage);

        await vm.ToggleCommand.ExecuteAsync(null);
        Assert.Equal("Kytke etäyhteys pois", vm.ToggleText);
        Assert.StartsWith("Päällä. Etäkuuntelija osoitteissa 127.0.0.1:47822", vm.StatusText, StringComparison.Ordinal);

        await vm.NewTokenLabelChangedAndCreateAsync("claude-ai");
        var row = Assert.Single(vm.Clients);
        Assert.Equal("Etätunnus", row.KindText);
        Assert.Equal("Ei koskaan", row.LastUsed);
        Assert.Equal("Vain luku, ei profiileja, ei rajapintoja, ei jaettuja kansioita.", RemoteClientRow.Summarize(ClientPolicy.RemoteDefault));
    }

    [Fact]
    public void The_policy_editor_and_consent_speak_finnish()
    {
        using var _ = UiCulture.Use("fi-FI");
        var editor = new ClientPolicyEditorViewModel(new ClientPolicy { AllowedProfiles = ["gone"] }, ["shop"]) { MaxRowsText = "0" };

        Assert.Equal("gone (profiilia ei enää ole)", editor.Profiles.Single(p => p.Name == "gone").DisplayName);
        Assert.Null(editor.TryBuild(out var error));
        Assert.StartsWith("Rivien rajan on oltava kokonaisluku 1–", error, StringComparison.Ordinal);

        var prompt = new ConsentPromptViewModel(new ConsentRequest("ChatGPT", "id", "chatgpt.com", "K7Q"), [], DateTimeOffset.UnixEpoch);
        Assert.Equal("Yhdistetäänkö ”ChatGPT” local-mcp:hen?", prompt.Title);
        Assert.Equal("Asiakkaat", new ClientsFeature().Title);
    }
}

/// <summary>Test shorthand: types a label and creates a remote token.</summary>
internal static class RemoteAccessViewModelTestExtensions
{
    public static async Task NewTokenLabelChangedAndCreateAsync(this RemoteAccessViewModel vm, string label)
    {
        vm.NewTokenLabel = label;
        await vm.CreateTokenCommand.ExecuteAsync(null);
    }
}
