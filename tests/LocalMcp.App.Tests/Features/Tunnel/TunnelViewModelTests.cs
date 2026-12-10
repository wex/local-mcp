using System.Globalization;
using LocalMcp.App.Features.Tunnel;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Tunnel;

public sealed class TunnelViewModelTests
{
    private const string Url = "https://quiet-fox.ngrok-free.app";

    private readonly FakeTunnelService _tunnel = new();
    private readonly FakeTunnelSettings _settings = new();
    private readonly FakeTunnelSecrets _secrets = new();
    private readonly FakeTunnelSetup _setup = new();
    private readonly InMemoryRemoteAccessSettings _remote = new();
    private readonly RecordingClipboard _clipboard = new();
    private readonly ScriptedConfirm _confirm = new();
    private readonly RecordingBrowser _browser = new();

    public TunnelViewModelTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
    }

    private TunnelViewModel Create() => new(_tunnel, _settings, _secrets, _setup, _remote, _clipboard, _confirm, _browser);

    [Fact]
    public async Task Signing_in_stores_the_token_clears_the_field_and_selects_ngrok()
    {
        using var vm = Create();
        vm.NgrokToken = "  my-authtoken  ";

        await vm.SignInNgrokCommand.ExecuteAsync(null);

        Assert.Equal("my-authtoken", _secrets.Values[TunnelSecretKind.NgrokAuthtoken]);
        Assert.Equal(string.Empty, vm.NgrokToken);
        Assert.Equal(TunnelProvider.Ngrok, _settings.Current.Provider);
        Assert.Contains("refresh", _tunnel.Calls);
        Assert.False(vm.MessageIsError);
        Assert.DoesNotContain("my-authtoken", vm.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signing_in_without_a_token_stores_nothing()
    {
        using var vm = Create();
        await vm.SignInNgrokCommand.ExecuteAsync(null);
        Assert.Empty(_secrets.Values);
        Assert.True(vm.MessageIsError);
        Assert.Equal("Paste the token first.", vm.Message);
    }

    [Fact]
    public async Task Cloudflare_setup_uses_the_pasted_token_once_and_forgets_it()
    {
        using var vm = Create();
        vm.SelectedProvider = TunnelProvider.Cloudflare;
        vm.CloudflareHostname = "mcp.example.com";
        vm.CloudflareApiToken = "cf-api-token";

        await vm.SetUpCloudflareCommand.ExecuteAsync(null);

        Assert.Equal(("cf-api-token", "mcp.example.com"), Assert.Single(_setup.SetUps));
        Assert.Equal(string.Empty, vm.CloudflareApiToken);
        Assert.Contains("mcp.example.com", vm.Message, StringComparison.Ordinal);
        Assert.Empty(_secrets.Values);
    }

    [Fact]
    public async Task A_failed_cloudflare_setup_shows_the_reason()
    {
        _setup.Failure = new LocalMcpException(ErrorCode.ConnectionFailed, "Cloudflare refused to create the tunnel (HTTP 403).");
        using var vm = Create();
        vm.CloudflareHostname = "mcp.example.com";
        vm.CloudflareApiToken = "cf-api-token";

        await vm.SetUpCloudflareCommand.ExecuteAsync(null);

        Assert.True(vm.MessageIsError);
        Assert.Equal("Cloudflare refused to create the tunnel (HTTP 403).", vm.Message);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Choosing_a_provider_saves_it()
    {
        using var vm = Create();
        vm.SelectedProvider = TunnelProvider.Ngrok;
        await Task.Yield();
        Assert.Equal(TunnelProvider.Ngrok, _settings.Current.Provider);
        Assert.True(vm.IsNgrok);
        Assert.False(vm.IsManual);

        vm.StartWithRemoteAccess = false;
        Assert.False(_settings.Current.StartWithRemoteAccess);
    }

    [Fact]
    public async Task A_chosen_agent_path_is_saved_for_the_selected_provider()
    {
        _settings.Current = new TunnelOptions { Provider = TunnelProvider.Cloudflare };
        using var vm = Create();
        vm.AgentPathText = "\"C:\\Tools\\cloudflared.exe\"";
        await vm.SaveAgentPathCommand.ExecuteAsync(null);
        Assert.Equal(@"C:\Tools\cloudflared.exe", _settings.Current.CloudflaredPath);
        Assert.Null(_settings.Current.NgrokPath);

        vm.AgentPathText = "ngrok.exe";
        await vm.SaveAgentPathCommand.ExecuteAsync(null);
        Assert.True(vm.MessageIsError, "a relative path is refused by the settings");
        Assert.Equal(@"C:\Tools\cloudflared.exe", _settings.Current.CloudflaredPath);
    }

    [Fact]
    public async Task Install_runs_only_after_the_user_agrees()
    {
        using var vm = Create();
        _confirm.Answer = false;
        await vm.InstallNgrokCommand.ExecuteAsync(null);
        Assert.Equal(0, _setup.Installs);
        Assert.Contains("winget install --id Ngrok.Ngrok -e", _confirm.Asked[0].Message, StringComparison.Ordinal);

        _confirm.Answer = true;
        _setup.Agent = new TunnelAgentInfo(TunnelProvider.Ngrok, @"C:\Links\ngrok.exe", "ngrok, Inc.", null);
        _settings.Current = new TunnelOptions { Provider = TunnelProvider.Ngrok };
        await vm.InstallNgrokCommand.ExecuteAsync(null);
        Assert.Equal(1, _setup.Installs);
        Assert.True(vm.IsAgentFound);
        Assert.Equal("Found: C:\\Links\\ngrok.exe (signed by ngrok, Inc.).", vm.AgentText);
    }

    [Fact]
    public async Task Download_runs_only_after_the_user_agrees()
    {
        using var vm = Create();
        _confirm.Answer = false;
        await vm.DownloadCloudflaredCommand.ExecuteAsync(null);
        Assert.Equal(0, _setup.Downloads);
        _confirm.Answer = true;
        await vm.DownloadCloudflaredCommand.ExecuteAsync(null);
        Assert.Equal(1, _setup.Downloads);

        // Progress<T> reports on the thread pool here (no UI context).
        for (var i = 0; i < 200 && vm.DownloadPercent < 100; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(100, vm.DownloadPercent);
    }

    [Fact]
    public async Task Online_shows_the_url_and_copy_copies_the_mcp_endpoint()
    {
        await _remote.SaveAsync(new RemoteAccessOptions { Enabled = true, PublicBaseUrl = Url }, TestContext.Current.CancellationToken);
        using var vm = Create();
        _tunnel.Set(new TunnelStatus(TunnelState.Online, TunnelProvider.Ngrok) { PublicUrl = Url, OnlineSince = DateTimeOffset.UnixEpoch });

        Assert.Equal(TunnelStatusKind.Good, vm.StatusKind);
        Assert.StartsWith($"Online at {Url} since ", vm.StatusText, StringComparison.Ordinal);
        Assert.True(vm.CanStop);
        Assert.False(vm.CanStart);
        vm.CopyEndpointCommand.Execute(null);
        Assert.Equal(Url + "/mcp", _clipboard.Text);
    }

    [Fact]
    public async Task A_changed_url_is_taken_only_after_the_user_confirms()
    {
        using var vm = Create();
        _tunnel.Set(new TunnelStatus(TunnelState.UrlChanged, TunnelProvider.Ngrok) { PublicUrl = "https://new.ngrok-free.app", StoredUrl = Url });

        Assert.True(vm.IsUrlChanged);
        Assert.Contains("https://new.ngrok-free.app", vm.UrlChangedText, StringComparison.Ordinal);
        Assert.Equal(Url, vm.PublicUrl);
        Assert.Equal(TunnelStatusKind.Bad, vm.StatusKind);

        _confirm.Answer = false;
        await vm.AcceptNewUrlCommand.ExecuteAsync(null);
        Assert.DoesNotContain("accept", _tunnel.Calls);
        Assert.Contains("OAuth", _confirm.Asked[0].Message, StringComparison.Ordinal);

        _confirm.Answer = true;
        await vm.AcceptNewUrlCommand.ExecuteAsync(null);
        Assert.Contains("accept", _tunnel.Calls);

        await vm.KeepUrlCommand.ExecuteAsync(null);
        Assert.Contains("keep", _tunnel.Calls);
    }

    [Fact]
    public async Task Start_and_stop_go_to_the_tunnel()
    {
        using var vm = Create();
        _tunnel.Set(new TunnelStatus(TunnelState.Stopped, TunnelProvider.Ngrok));
        Assert.True(vm.CanStart);
        await vm.StartCommand.ExecuteAsync(null);
        await vm.StopCommand.ExecuteAsync(null);
        Assert.Equal(["start", "stop"], _tunnel.Calls);
    }

    [Fact]
    public void The_token_pages_open_in_the_browser()
    {
        using var vm = Create();
        vm.OpenTokenPageCommand.Execute(null);
        vm.SelectedProvider = TunnelProvider.Cloudflare;
        vm.OpenTokenPageCommand.Execute(null);
        Assert.Equal([TunnelViewModel.NgrokTokenPage, TunnelViewModel.CloudflareTokenPage], _browser.Opened);
    }

    [Theory]
    [InlineData("en-US", TunnelProblem.BadToken, "The provider refused the token.")]
    [InlineData("fi-FI", TunnelProblem.BadToken, "Palvelu hylkäsi tunnuksen.")]
    [InlineData("en-US", TunnelProblem.SignatureFailed, "signature check failed")]
    [InlineData("fi-FI", TunnelProblem.SignatureFailed, "allekirjoituksen tarkistus epäonnistui")]
    [InlineData("fi-FI", TunnelProblem.Quota, "käyttöraja")]
    public void Errors_read_in_the_ui_language(string culture, TunnelProblem problem, string expected)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        var (text, kind) = TunnelViewModel.Describe(new TunnelStatus(TunnelState.Error, TunnelProvider.Ngrok) { Problem = problem }, remoteAccessOn: true);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.Equal(TunnelStatusKind.Bad, kind);
    }

    [Fact]
    public void Every_state_has_a_text_in_both_languages()
    {
        foreach (var culture in new[] { "en-US", "fi-FI" })
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            foreach (var state in Enum.GetValues<TunnelState>())
            {
                foreach (var provider in new[] { TunnelProvider.Ngrok, TunnelProvider.Cloudflare })
                {
                    foreach (var problem in Enum.GetValues<TunnelProblem>())
                    {
                        var (text, _) = TunnelViewModel.Describe(new TunnelStatus(state, provider) { Problem = problem, PublicUrl = Url }, remoteAccessOn: false);
                        Assert.False(string.IsNullOrWhiteSpace(text), $"{culture} {state} {provider}");
                        Assert.DoesNotContain("[[", text, StringComparison.Ordinal);
                    }
                }
            }
        }
    }
}
