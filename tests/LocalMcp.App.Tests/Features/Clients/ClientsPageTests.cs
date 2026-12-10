using System.IO;
using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Tunnel;
using LocalMcp.App.Localization;
using LocalMcp.App.Tests.Features.Tunnel;
using LocalMcp.App.Tests.Shell;
using LocalMcp.Core.Clients;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Http;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.App.Tests.Features.Clients;

/// <summary>
/// The Clients page as composed (WP 6E): the tunnel panel in the remote section, the manual
/// tunnel guides only for the manual provider, and the page in English and Finnish. With
/// <c>LOCALMCP_SCREENSHOTS</c> set, it writes PNGs of the sections and the consent dialog.
/// </summary>
public sealed class ClientsPageTests : IDisposable
{
    private const string Url = "https://quiet-fox.ngrok-free.app";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "local-mcp-tests", "clients-page-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero));
    private readonly InMemoryRemoteAccessSettings _remote = new();
    private readonly FakeTokenStore _tokens = new();
    private readonly FakeTunnelService _tunnel = new();
    private readonly FakeTunnelSettings _tunnelSettings = new();
    private readonly FakeTunnelSecrets _secrets = new();
    private readonly FakeTunnelSetup _setup = new();
    private readonly InMemoryClientPolicyStore _policies = new();
    private readonly PairingWindow _pairing;

    public ClientsPageTests()
    {
        _pairing = new PairingWindow(_time);
    }

    public void Dispose()
    {
        _pairing.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void The_tunnel_panel_is_in_the_remote_section_when_tunnels_are_registered() => ShellTestSupport.RunOnSta(() =>
    {
        using var provider = Services(withTunnel: true);
        var view = ClientsFeature.CreateClientsView(provider);

        var panel = Assert.IsType<TunnelPanel>(view.TunnelPanel);
        Assert.IsType<TunnelViewModel>(panel.DataContext);
    });

    [Fact]
    public void Without_tunnel_services_there_is_no_panel_and_the_manual_guides_show() => ShellTestSupport.RunOnSta(() =>
    {
        using var provider = Services(withTunnel: false);
        var view = ClientsFeature.CreateClientsView(provider);
        PageRendering.Layout(view);

        Assert.Null(view.TunnelPanel);
        Assert.True(view.ShowsManualTunnelGuides);
    });

    [Fact]
    public void The_manual_guides_show_only_while_the_provider_is_manual() => ShellTestSupport.RunOnSta(() =>
    {
        using var provider = Services(withTunnel: true);
        var view = ClientsFeature.CreateClientsView(provider);
        PageRendering.Layout(view);
        Assert.True(view.ShowsManualTunnelGuides);

        _tunnelSettings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Ngrok }).GetAwaiter().GetResult();
        view.UpdateLayout();
        Assert.False(view.ShowsManualTunnelGuides);

        _tunnelSettings.SaveAsync(new TunnelOptions { Provider = TunnelProvider.Manual }).GetAwaiter().GetResult();
        view.UpdateLayout();
        Assert.True(view.ShowsManualTunnelGuides);
    });

    [Theory]
    [InlineData("en-US", "Connect a client", "Remote access (cloud clients)", "Tunnel")]
    [InlineData("fi-FI", "Yhdistä asiakas", "Etäyhteys (pilviasiakkaat)", "Tunneli")]
    public void The_page_renders_in_the_ui_language(string culture, string heading, string remoteTitle, string tunnelTitle) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        SeedOnlineNgrokTunnel();
        using var provider = Services(withTunnel: true);
        var view = ClientsFeature.CreateClientsView(provider);
        var remote = (RemoteAccessViewModel)view.RemoteSection.DataContext;
        remote.LoadAsync().GetAwaiter().GetResult();
        remote.SelectedClient = remote.Clients.First();
        var page = PageRendering.Layout(view);

        var texts = PageRendering.Texts(page).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(heading, texts);
        Assert.Contains(remoteTitle, texts);
        Assert.Contains(tunnelTitle, texts);
        Assert.Empty(PageRendering.Clipped(page));
        if (culture == "fi-FI")
        {
            // Nothing English is left on the page but names, commands, URLs and code.
            Assert.DoesNotContain(texts, t => t is "Save" or "Revoke" or "Copy URL" or "Status:" or "Never" or "Created");
            Assert.Contains("Tallenna", texts);
            Assert.Contains("Peru", texts);
        }

        PageRendering.Screenshot(view.HttpSection, $"clients-http-{culture}");
        PageRendering.Screenshot(view.RemoteSection, $"clients-remote-{culture}");
        PageRendering.Screenshot(page, $"clients-page-{culture}");
    });

    [Theory]
    [InlineData("en-US", "Host rewrites", "Cloudflare Tunnel")]
    [InlineData("fi-FI", "Host-uudelleenkirjoitukset", "Cloudflare Tunnel")]
    public void Dev_tunnels_is_not_offered_and_the_host_rewrites_are_under_advanced(string culture, string hostRewrites, string lastGuide) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        using var provider = Services(withTunnel: true);
        var view = ClientsFeature.CreateClientsView(provider);
        ((RemoteAccessViewModel)view.RemoteSection.DataContext).LoadAsync().GetAwaiter().GetResult();
        var page = PageRendering.Layout(view);
        Assert.True(view.ShowsManualTunnelGuides);
        Assert.DoesNotContain(hostRewrites, PageRendering.Texts(page));

        // Every expander open: the Advanced settings and each manual tunnel guide.
        for (var pass = 0; pass < 3; pass++)
        {
            foreach (var expander in Descendants<Expander>(page).ToList())
            {
                expander.IsExpanded = true;
            }

            page.UpdateLayout();
        }

        var texts = PageRendering.Texts(page).ToList();
        Assert.Contains(hostRewrites, texts);
        Assert.Contains(lastGuide, texts);
        Assert.DoesNotContain(texts, t => t.Contains("devtunnel", StringComparison.OrdinalIgnoreCase) || t.Contains("dev tunnel", StringComparison.OrdinalIgnoreCase));

        var advanced = Assert.Single(Descendants<Expander>(page), e => e.Header is string header && header == T.Get("Clients.AdvancedTitle"));
        Assert.Contains(hostRewrites, PageRendering.Texts(advanced));
        Assert.Empty(PageRendering.Clipped(page));
    });

    [Theory]
    [InlineData("en-US", "Connect \"ChatGPT\" to local-mcp?", "Approve")]
    [InlineData("fi-FI", "Yhdistetäänkö ”ChatGPT” local-mcp:hen?", "Hyväksy")]
    public void The_consent_dialog_renders_in_the_ui_language(string culture, string title, string approve) => ShellTestSupport.RunOnSta(() =>
    {
        PageRendering.UseCulture(culture);
        var prompt = new ConsentPromptViewModel(new ConsentRequest("ChatGPT", "https://chatgpt.com/oauth/client.json", "chatgpt.com", "K7Q-4M2"), ["crm", "shop"], _time.GetUtcNow());
        var window = new ConsentWindow(prompt);
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.DataContext = prompt;
        var page = PageRendering.Layout(new Border { Width = 588, Height = 708, Child = content }, 620);

        var texts = PageRendering.Texts(page).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("[[", StringComparison.Ordinal));
        Assert.Contains(title, texts);
        Assert.Contains(approve, texts);
        Assert.Empty(PageRendering.Clipped(page));
        Assert.Equal(culture == "fi-FI" ? "local-mcp: yhdistä pilviasiakas" : "local-mcp: connect a cloud client", window.Title);
        PageRendering.Screenshot(page, $"clients-consent-{culture}");
        window.Close();
    });

    private static IEnumerable<TElement> Descendants<TElement>(DependencyObject root)
        where TElement : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TElement match)
            {
                yield return match;
            }

            foreach (var below in Descendants<TElement>(child))
            {
                yield return below;
            }
        }
    }

    private void SeedOnlineNgrokTunnel()
    {
        _tunnelSettings.Current = new TunnelOptions { Provider = TunnelProvider.Ngrok };
        _secrets.Values[TunnelSecretKind.NgrokAuthtoken] = "x";
        _setup.Agent = new TunnelAgentInfo(TunnelProvider.Ngrok, @"C:\Users\me\AppData\Local\Microsoft\WinGet\Links\ngrok.exe", "ngrok, Inc.", null);
        _remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }).GetAwaiter().GetResult();
        _tunnel.Set(new TunnelStatus(TunnelState.Online, TunnelProvider.Ngrok) { PublicUrl = Url, OnlineSince = _time.GetUtcNow() });
        var token = _tokens.CreateAsync("claude-ai", ClientTokenKind.Remote).GetAwaiter().GetResult();
        _policies.SaveAsync(token.Token.Id, new ClientPolicy { AllowedProfiles = ["shop"] }).GetAwaiter().GetResult();
    }

    private ServiceProvider Services(bool withTunnel)
    {
        Directory.CreateDirectory(_dir);
        var services = new ServiceCollection();
        services.AddSingleton<IClientConfigLocations>(new ClientConfigTests.TempLocations(
            Path.Combine(_dir, "app", "local-mcp-bridge.exe"),
            Path.Combine(_dir, "Claude", "claude_desktop_config.json"),
            Path.Combine(_dir, ".claude.json"),
            Path.Combine(_dir, ".copilot", "mcp-config.json"),
            Path.Combine(_dir, "Code", "User", "mcp.json")));
        services.AddSingleton<IClipboardService>(new ClientConfigTests.FakeClipboard());
        services.AddSingleton<IConfirmationPrompt>(new FakeConfirm());
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IHttpTransportSettings>(new FixedHttpSettings());
        services.AddSingleton<IClientTokenStore>(_tokens);
        services.AddSingleton(new HttpTransportStatus());
        services.AddTransient<ClientsViewModel>();

        services.AddSingleton<IRemoteAccessSettings>(_remote);
        services.AddSingleton<IPairingWindow>(_pairing);
        services.AddSingleton<IReachabilityProbe>(new FakeProbe());
        services.AddSingleton<IRemoteAccessNotice>(new FakeNotice());
        services.AddSingleton<IProfileStore>(new InMemoryProfileStore(TestProfiles.Sqlite("shop"), TestProfiles.Sqlite("crm")));
        services.AddSingleton<IClientPolicyStore>(_policies);
        services.AddSingleton<IOAuthClientStore>(new InMemoryOAuthClientStore());

        if (withTunnel)
        {
            services.AddSingleton<ITunnelService>(_tunnel);
            services.AddSingleton<ITunnelSettings>(_tunnelSettings);
            services.AddSingleton<ITunnelSecrets>(_secrets);
            services.AddSingleton<ITunnelSetup>(_setup);
            services.AddSingleton<IExternalLauncher>(new RecordingBrowser());
        }

        return services.BuildServiceProvider();
    }

    private sealed class FixedHttpSettings : IHttpTransportSettings
    {
        public HttpTransportOptions Current { get; private set; } = new();

        public string? Problem => null;

        public event EventHandler? Changed;

        public Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default)
        {
            Current = options;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }
    }
}
