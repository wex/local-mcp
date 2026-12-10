using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Tunnel;

/// <summary>A provider as the panel offers it.</summary>
internal sealed record ProviderChoice(TunnelProvider Value, string Name, string Description);

/// <summary>How the status line is coloured.</summary>
internal enum TunnelStatusKind
{
    Neutral,
    Good,
    Warning,
    Bad,
}

/// <summary>
/// The tunnel panel (WP 6A, decision 0002): the provider, signing in (a pasted token, with a
/// link to the provider's token page), installing the agent, starting and stopping it, its
/// status and the public URL, and the decision when the agent reports a different URL.
/// </summary>
/// <remarks>
/// Create it on the UI thread: it captures the current <see cref="SynchronizationContext"/> and
/// posts status changes there. Dispose it to stop listening. Every text comes from the
/// <c>Tunnel</c> resources; the English detail the tunnel gives (the agent's own words) is shown
/// as it is.
/// </remarks>
internal sealed partial class TunnelViewModel : ObservableObject, IDisposable
{
    public static readonly Uri NgrokTokenPage = new("https://dashboard.ngrok.com/get-started/your-authtoken");

    public static readonly Uri NgrokDomainsPage = new("https://dashboard.ngrok.com/domains");

    public static readonly Uri CloudflareTokenPage = new("https://dash.cloudflare.com/profile/api-tokens");

    private readonly ITunnelService _tunnel;
    private readonly ITunnelSettings _settings;
    private readonly ITunnelSecrets _secrets;
    private readonly ITunnelSetup _setup;
    private readonly IRemoteAccessSettings _remote;
    private readonly IClipboardService _clipboard;
    private readonly IConfirmationPrompt _confirm;
    private readonly IExternalLauncher _browser;
    private readonly SynchronizationContext? _uiContext;
    private bool _loading;
    private bool _disposed;

    public TunnelViewModel(
        ITunnelService tunnel,
        ITunnelSettings settings,
        ITunnelSecrets secrets,
        ITunnelSetup setup,
        IRemoteAccessSettings remote,
        IClipboardService clipboard,
        IConfirmationPrompt confirm,
        IExternalLauncher browser)
    {
        _tunnel = tunnel;
        _settings = settings;
        _secrets = secrets;
        _setup = setup;
        _remote = remote;
        _clipboard = clipboard;
        _confirm = confirm;
        _browser = browser;
        _uiContext = SynchronizationContext.Current;
        Providers =
        [
            new(TunnelProvider.Manual, T.Get("Tunnel.ProviderManual"), T.Get("Tunnel.ProviderManualHint")),
            new(TunnelProvider.Ngrok, T.Get("Tunnel.ProviderNgrok"), T.Get("Tunnel.ProviderNgrokHint")),
            new(TunnelProvider.Cloudflare, T.Get("Tunnel.ProviderCloudflare"), T.Get("Tunnel.ProviderCloudflareHint")),
        ];

        ReadSettings();
        ReadStatus();
        _tunnel.StatusChanged += OnStatusChanged;
        _settings.Changed += OnSettingsChanged;
        _remote.Changed += OnStatusChanged;
    }

    public IReadOnlyList<ProviderChoice> Providers { get; }

    // ---- Settings ----------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManual), nameof(IsNgrok), nameof(IsCloudflare), nameof(ProviderDescription), nameof(TokenPageText))]
    public partial TunnelProvider SelectedProvider { get; set; }

    public bool IsManual => SelectedProvider == TunnelProvider.Manual;

    public bool IsNgrok => SelectedProvider == TunnelProvider.Ngrok;

    public bool IsCloudflare => SelectedProvider == TunnelProvider.Cloudflare;

    public string ProviderDescription => Providers.First(p => p.Value == SelectedProvider).Description;

    [ObservableProperty]
    public partial bool StartWithRemoteAccess { get; set; }

    [ObservableProperty]
    public partial string NgrokDomainText { get; set; } = string.Empty;

    /// <summary>The agent's path as the user chose it (ngrok.exe or cloudflared.exe for the selected provider); empty to search.</summary>
    [ObservableProperty]
    public partial string AgentPathText { get; set; } = string.Empty;

    /// <summary>The ngrok authtoken as pasted; cleared once it is stored.</summary>
    [ObservableProperty]
    public partial string NgrokToken { get; set; } = string.Empty;

    /// <summary>The Cloudflare API token as pasted; cleared after setup (it is never stored).</summary>
    [ObservableProperty]
    public partial string CloudflareApiToken { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CloudflareHostname { get; set; } = string.Empty;

    /// <summary>The configured Cloudflare tunnel, e.g. "mcp.example.com (tunnel local-mcp-pc)", or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudflareSetUp))]
    public partial string? CloudflareSetUpText { get; private set; }

    public bool IsCloudflareSetUp => CloudflareSetUpText is not null;

    public string TokenPageText => IsCloudflare ? CloudflareTokenPage.AbsoluteUri : NgrokTokenPage.AbsoluteUri;

    // ---- Agent -------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAgentFound), nameof(IsAgentMissing))]
    public partial string? AgentPath { get; private set; }

    public bool IsAgentFound => AgentPath is not null;

    public bool IsAgentMissing => AgentPath is null;

    /// <summary>"Found: path (signed by X)", "Not found" or the signature problem.</summary>
    [ObservableProperty]
    public partial string AgentText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool AgentProblem { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut))]
    public partial bool IsSignedIn { get; private set; }

    public bool IsSignedOut => !IsSignedIn;

    // ---- Status ------------------------------------------------------------------------

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The tunnel's English detail (the agent's own words), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusDetail))]
    public partial string? StatusDetail { get; private set; }

    public bool HasStatusDetail => StatusDetail is not null;

    [ObservableProperty]
    public partial TunnelStatusKind StatusKind { get; private set; }

    [ObservableProperty]
    public partial bool CanStart { get; private set; }

    [ObservableProperty]
    public partial bool CanStop { get; private set; }

    /// <summary>The public URL in use (stored for remote access, or the one the agent reports), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPublicUrl), nameof(EndpointUrl))]
    public partial string? PublicUrl { get; private set; }

    public bool HasPublicUrl => PublicUrl is not null;

    public string? EndpointUrl => PublicUrl is null ? null : PublicUrl.TrimEnd('/') + HttpTransportOptions.EndpointPath;

    [ObservableProperty]
    public partial bool IsUrlChanged { get; private set; }

    [ObservableProperty]
    public partial string? UrlChangedText { get; private set; }

    [ObservableProperty]
    public partial bool IsRemoteAccessOn { get; private set; }

    // ---- Messages ----------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string? Message { get; private set; }

    public bool HasMessage => Message is not null;

    [ObservableProperty]
    public partial bool MessageIsError { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInNgrokCommand), nameof(SetUpCloudflareCommand), nameof(InstallNgrokCommand), nameof(DownloadCloudflaredCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Download progress 0-100 while cloudflared downloads.</summary>
    [ObservableProperty]
    public partial double DownloadPercent { get; private set; }

    /// <summary>Re-reads the agent and sign-in state.</summary>
    public async Task LoadAsync()
    {
        ReadSettings();
        await RefreshAgentAsync().ConfigureAwait(true);
        ReadStatus();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tunnel.StatusChanged -= OnStatusChanged;
        _settings.Changed -= OnSettingsChanged;
        _remote.Changed -= OnStatusChanged;
    }

    // ---- Commands ----------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task SignInNgrokAsync()
    {
        if (NgrokToken.Trim().Length == 0)
        {
            Show(T.Get("Tunnel.PasteTokenFirst"), error: true);
            return;
        }

        await BusyAsync(async () =>
        {
            await _secrets.SetAsync(TunnelSecretKind.NgrokAuthtoken, NgrokToken).ConfigureAwait(true);
            NgrokToken = string.Empty;
            if (_settings.Current.Provider != TunnelProvider.Ngrok)
            {
                await _settings.SaveAsync(_settings.Current with { Provider = TunnelProvider.Ngrok }).ConfigureAwait(true);
            }

            await _tunnel.RefreshAsync().ConfigureAwait(true);
            Show(T.Get("Tunnel.SignedIn"), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        var kind = IsCloudflare ? TunnelSecretKind.CloudflareRunToken : TunnelSecretKind.NgrokAuthtoken;
        if (!_confirm.Confirm(T.Get("Tunnel.SignOutTitle"), T.Get("Tunnel.SignOutQuestion")))
        {
            return;
        }

        await BusyAsync(async () =>
        {
            await _tunnel.StopAsync().ConfigureAwait(true);
            await _secrets.RemoveAsync(kind).ConfigureAwait(true);
            await _tunnel.RefreshAsync().ConfigureAwait(true);
            Show(T.Get("Tunnel.SignedOut"), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task SetUpCloudflareAsync()
    {
        if (CloudflareApiToken.Trim().Length == 0)
        {
            Show(T.Get("Tunnel.PasteTokenFirst"), error: true);
            return;
        }

        var token = CloudflareApiToken;
        CloudflareApiToken = string.Empty;
        await BusyAsync(async () =>
        {
            Show(T.Get("Tunnel.SettingUp"), error: false);
            var config = await _setup.SetUpCloudflareAsync(token, CloudflareHostname).ConfigureAwait(true);
            await _tunnel.RefreshAsync().ConfigureAwait(true);
            Show(T.Format("Tunnel.SetUpDone", config.Hostname), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task InstallNgrokAsync()
    {
        if (!_confirm.Confirm(T.Get("Tunnel.InstallTitle"), T.Format("Tunnel.InstallQuestion", "winget install --id Ngrok.Ngrok -e")))
        {
            return;
        }

        await BusyAsync(async () =>
        {
            Show(T.Get("Tunnel.Installing"), error: false);
            var code = await _setup.InstallNgrokAsync().ConfigureAwait(true);
            await RefreshAgentAsync().ConfigureAwait(true);
            await _tunnel.RefreshAsync().ConfigureAwait(true);
            if (IsAgentFound)
            {
                Show(T.Get("Tunnel.Installed"), error: false);
            }
            else
            {
                Show(T.Format("Tunnel.InstallFailed", code.ToString(CultureInfo.InvariantCulture)), error: true);
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task DownloadCloudflaredAsync()
    {
        if (!_confirm.Confirm(T.Get("Tunnel.DownloadTitle"), T.Get("Tunnel.DownloadQuestion")))
        {
            return;
        }

        await BusyAsync(async () =>
        {
            Show(T.Get("Tunnel.Downloading"), error: false);
            DownloadPercent = 0;
            var progress = new Progress<double>(p => DownloadPercent = Math.Round(p * 100));
            await _setup.DownloadCloudflaredAsync(progress).ConfigureAwait(true);
            await RefreshAgentAsync().ConfigureAwait(true);
            await _tunnel.RefreshAsync().ConfigureAwait(true);
            Show(T.Get("Tunnel.Downloaded"), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenTokenPage() => _browser.OpenUrl(IsCloudflare ? CloudflareTokenPage : NgrokTokenPage);

    [RelayCommand]
    private void OpenNgrokDomains() => _browser.OpenUrl(NgrokDomainsPage);

    [RelayCommand]
    private async Task SaveNgrokDomainAsync()
    {
        var domain = NgrokDomainText.Trim();
        if (domain.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            domain = domain[8..];
        }

        domain = domain.TrimEnd('/');
        await BusyAsync(async () =>
        {
            await _settings.SaveAsync(_settings.Current with { NgrokDomain = domain.Length == 0 ? null : domain }).ConfigureAwait(true);
            Show(T.Get("Tunnel.Saved"), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SaveAgentPathAsync()
    {
        var path = AgentPathText.Trim().Trim('"');
        var value = path.Length == 0 ? null : path;
        await BusyAsync(async () =>
        {
            var options = _settings.Current;
            await _settings.SaveAsync(options.Provider == TunnelProvider.Cloudflare
                ? options with { CloudflaredPath = value }
                : options with { NgrokPath = value }).ConfigureAwait(true);
            await RefreshAgentAsync().ConfigureAwait(true);
            await _tunnel.RefreshAsync().ConfigureAwait(true);
            Show(T.Get("Tunnel.Saved"), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task StartAsync() => BusyAsync(async () =>
    {
        Message = null;
        await _tunnel.StartAsync().ConfigureAwait(true);
    });

    [RelayCommand]
    private Task StopAsync() => BusyAsync(async () =>
    {
        Message = null;
        await _tunnel.StopAsync().ConfigureAwait(true);
    });

    /// <summary>Takes the URL the agent reports, after the user confirms that OAuth clients must connect again.</summary>
    [RelayCommand]
    private async Task AcceptNewUrlAsync()
    {
        var status = _tunnel.Status;
        if (status.State != TunnelState.UrlChanged
            || !_confirm.Confirm(T.Get("Tunnel.UrlChangedTitle"), T.Format("Tunnel.UrlChangedQuestion", status.StoredUrl ?? string.Empty, status.PublicUrl ?? string.Empty)))
        {
            return;
        }

        await BusyAsync(async () =>
        {
            await _tunnel.AcceptReportedUrlAsync().ConfigureAwait(true);
            Show(T.Get("Tunnel.UrlAccepted"), error: false);
        }).ConfigureAwait(true);
    }

    [RelayCommand]
    private Task KeepUrlAsync() => BusyAsync(async () =>
    {
        await _tunnel.KeepStoredUrlAsync().ConfigureAwait(true);
        Show(T.Get("Tunnel.UrlKept"), error: false);
    });

    [RelayCommand]
    private void CopyEndpoint()
    {
        if (EndpointUrl is null)
        {
            return;
        }

        try
        {
            _clipboard.SetText(EndpointUrl);
            Show(T.Get("Tunnel.Copied"), error: false);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Show(T.Get("Tunnel.ClipboardBusy"), error: true);
        }
    }

    private bool NotBusy() => !IsBusy;

    partial void OnSelectedProviderChanged(TunnelProvider value)
    {
        if (!_loading && value != _settings.Current.Provider)
        {
            _ = BusyAsync(async () =>
            {
                await _settings.SaveAsync(_settings.Current with { Provider = value }).ConfigureAwait(true);
                await RefreshAgentAsync().ConfigureAwait(true);
            });
        }
    }

    partial void OnStartWithRemoteAccessChanged(bool value)
    {
        if (!_loading && value != _settings.Current.StartWithRemoteAccess)
        {
            _ = BusyAsync(() => _settings.SaveAsync(_settings.Current with { StartWithRemoteAccess = value }));
        }
    }

    // ---- Reading state -----------------------------------------------------------------

    private void ReadSettings()
    {
        _loading = true;
        try
        {
            var options = _settings.Current;
            SelectedProvider = options.Provider;
            StartWithRemoteAccess = options.StartWithRemoteAccess;
            NgrokDomainText = options.NgrokDomain ?? string.Empty;
            AgentPathText = (options.Provider == TunnelProvider.Cloudflare ? options.CloudflaredPath : options.NgrokPath) ?? string.Empty;
            if (options.Cloudflare is { } cf)
            {
                CloudflareHostname = cf.Hostname;
                CloudflareSetUpText = T.Format("Tunnel.CloudflareSetUpAs", cf.Hostname, cf.TunnelName);
            }
            else
            {
                CloudflareSetUpText = null;
            }

            if (_settings.Problem is { } problem)
            {
                Show(CoreText.ForUser(problem), error: true);
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task RefreshAgentAsync()
    {
        var provider = _settings.Current.Provider;
        if (provider == TunnelProvider.Manual)
        {
            AgentPath = null;
            AgentText = string.Empty;
            AgentProblem = false;
            IsSignedIn = false;
            return;
        }

        var info = await Task.Run(() => _setup.FindAgent(provider)).ConfigureAwait(true);
        AgentPath = info.Path;
        AgentProblem = info.Path is not null && info.Problem is not null;
        AgentText = info switch
        {
            { Path: null } => provider == TunnelProvider.Ngrok ? T.Get("Tunnel.NgrokNotFound") : T.Get("Tunnel.CloudflaredNotFound"),
            { Problem: { } problem } => T.Format("Tunnel.AgentRefused", info.Path, CoreText.ForUser(problem)),
            _ => T.Format("Tunnel.AgentFound", info.Path, info.Signer ?? string.Empty),
        };

        try
        {
            IsSignedIn = await _secrets.HasAsync(provider == TunnelProvider.Cloudflare ? TunnelSecretKind.CloudflareRunToken : TunnelSecretKind.NgrokAuthtoken).ConfigureAwait(true);
        }
        catch (PlatformNotSupportedException)
        {
            IsSignedIn = false;
        }
    }

    private void ReadStatus()
    {
        var status = _tunnel.Status;
        var remote = _remote.Current;
        IsRemoteAccessOn = remote.Enabled;
        PublicUrl = status.State == TunnelState.UrlChanged ? status.StoredUrl : remote.PublicBaseUrl ?? status.PublicUrl;
        IsUrlChanged = status.State == TunnelState.UrlChanged;
        UrlChangedText = IsUrlChanged ? T.Format("Tunnel.UrlChangedWarning", status.PublicUrl ?? string.Empty, status.StoredUrl ?? string.Empty) : null;
        if (status.AgentPath is { } path && AgentPath is null)
        {
            AgentPath = path;
        }

        // Every state past "not signed in" needs the token, so the status settles it too.
        if (status.State == TunnelState.NotSignedIn)
        {
            IsSignedIn = false;
        }
        else if (status.State is not (TunnelState.Manual or TunnelState.NotInstalled))
        {
            IsSignedIn = true;
        }

        (StatusText, StatusKind) = Describe(status, remote.Enabled);
        StatusDetail = CoreText.ForUser(status.Detail);
        CanStart = status.State is TunnelState.Stopped or TunnelState.Error;
        CanStop = status.State is TunnelState.WaitingForListener or TunnelState.Starting or TunnelState.Online or TunnelState.UrlChanged;
    }

    /// <summary>The status line in the UI language.</summary>
    internal static (string Text, TunnelStatusKind Kind) Describe(TunnelStatus status, bool remoteAccessOn)
    {
        ArgumentNullException.ThrowIfNull(status);
        var cloudflare = status.Provider == TunnelProvider.Cloudflare;
        return status.State switch
        {
            TunnelState.Manual => (T.Get("Tunnel.StatusManual"), TunnelStatusKind.Neutral),
            TunnelState.NotInstalled => (cloudflare ? T.Get("Tunnel.StatusNotInstalledCloudflare") : T.Get("Tunnel.StatusNotInstalledNgrok"), TunnelStatusKind.Warning),
            TunnelState.NotSignedIn => (cloudflare ? T.Get("Tunnel.StatusNotSetUpCloudflare") : T.Get("Tunnel.StatusNotSignedInNgrok"), TunnelStatusKind.Warning),
            TunnelState.Stopped when status.PublicUrl is { } learned && !remoteAccessOn => (T.Format("Tunnel.StatusUrlLearned", learned), TunnelStatusKind.Neutral),
            TunnelState.Stopped => (remoteAccessOn ? T.Get("Tunnel.StatusStopped") : T.Get("Tunnel.StatusStoppedRemoteOff"), TunnelStatusKind.Neutral),
            TunnelState.WaitingForListener => (T.Get("Tunnel.StatusWaiting"), TunnelStatusKind.Neutral),
            TunnelState.Starting when status.RetryAt is { } retry => (T.Format("Tunnel.StatusRestarting", retry.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)), TunnelStatusKind.Warning),
            TunnelState.Starting => (T.Get("Tunnel.StatusStarting"), TunnelStatusKind.Neutral),
            TunnelState.Online => (
                T.Format("Tunnel.StatusOnline", status.PublicUrl ?? string.Empty, (status.OnlineSince ?? DateTimeOffset.Now).ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
                TunnelStatusKind.Good),
            TunnelState.UrlChanged => (T.Get("Tunnel.StatusUrlChanged"), TunnelStatusKind.Bad),
            TunnelState.Error => (Problem(status.Problem), TunnelStatusKind.Bad),
            _ => (string.Empty, TunnelStatusKind.Neutral),
        };
    }

    private static string Problem(TunnelProblem problem) => problem switch
    {
        TunnelProblem.BadToken => T.Get("Tunnel.ProblemBadToken"),
        TunnelProblem.Quota => T.Get("Tunnel.ProblemQuota"),
        TunnelProblem.UrlInUse => T.Get("Tunnel.ProblemUrlInUse"),
        TunnelProblem.DomainNotAllowed => T.Get("Tunnel.ProblemDomain"),
        TunnelProblem.SignatureFailed => T.Get("Tunnel.ProblemSignature"),
        TunnelProblem.ListenerFailed => T.Get("Tunnel.ProblemListener"),
        TunnelProblem.SetupOutdated => T.Get("Tunnel.ProblemSetupOutdated"),
        _ => T.Get("Tunnel.ProblemAgent"),
    };

    private async Task BusyAsync(Func<Task> work)
    {
        IsBusy = true;
        try
        {
            await work().ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            Show(CoreText.ForUser(ex), error: true);
        }
        catch (PlatformNotSupportedException ex)
        {
            Show(CoreText.ForUser(ex), error: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Show(string message, bool error)
    {
        MessageIsError = error;
        Message = message;
    }

    private void OnStatusChanged(object? sender, EventArgs e) => OnUiThread(ReadStatus);

    private void OnSettingsChanged(object? sender, EventArgs e) => OnUiThread(() =>
    {
        ReadSettings();
        _ = RefreshAgentAsync();
    });

    private void OnUiThread(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (_uiContext is null || SynchronizationContext.Current == _uiContext)
        {
            action();
        }
        else
        {
            _uiContext.Post(_ =>
            {
                if (!_disposed)
                {
                    action();
                }
            }, null);
        }
    }
}
