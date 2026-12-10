using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The "Remote access (cloud clients)" section of the Clients page (decision 0001, 4.2-4.6):
/// the switch that is also the kill switch, the remote listener's settings, a reachability
/// check through the tunnel, tunnel instructions, the remote clients with their policies,
/// client setup texts and the OAuth pairing window.
/// </summary>
/// <remarks>
/// Create it on the UI thread: it captures the current <see cref="SynchronizationContext"/>
/// and posts store and pairing changes there. Dispose it to stop listening. The profile,
/// policy and OAuth client stores are optional, so the page composes before WP 5B and 5C are
/// merged: without a policy store the editor is not offered, without an OAuth client store
/// neither OAuth clients nor the pairing window are.
/// </remarks>
internal sealed partial class RemoteAccessViewModel : ObservableObject, IDisposable
{
    public const string PlaceholderEndpoint = "https://<your-tunnel>/mcp";

    public const string HeaderLine = "Authorization: Bearer <remote token>";

    public const string ApiKeyHeaderLine = "X-Api-Key: <remote token>";

    public const string PortHint =
        "The tunnel points here. Like the HTTP port, it listens on 127.0.0.1 and [::1] only, and accepts only remote tokens and OAuth sign-ins.";

    public const string HostRewritesHint =
        "Extra Host values to accept, for tunnels that rewrite the header, e.g. localhost:47822 for Dev Tunnels. Separate them with commas or spaces.";

    public const string TokenHint =
        "A remote token works only on the remote port, and local tokens never work there. It is shown once; only a hash is kept. "
        + "The vendor stores it: revoke it here when you stop using the client.";

    public const string PairingHint =
        "OAuth clients (ChatGPT, or Claude.ai without a token) can register and sign in only while this window is open. "
        + "local-mcp then shows a dialog to approve the client and choose what it may use.";

    private static readonly TimeSpan CountdownStep = TimeSpan.FromSeconds(1);

    private readonly IRemoteAccessSettings _settings;
    private readonly IClientTokenStore _tokens;
    private readonly IPairingWindow _pairing;
    private readonly IClipboardService _clipboard;
    private readonly IConfirmationPrompt _confirm;
    private readonly IReachabilityProbe _probe;
    private readonly IRemoteAccessNotice _notice;
    private readonly TimeProvider _time;
    private readonly IProfileStore? _profiles;
    private readonly IClientPolicyStore? _policies;
    private readonly IOAuthClientStore? _oauth;
    private readonly IHttpTransportSettings? _http;
    private readonly SynchronizationContext? _uiContext;
    private readonly LocalMcp.Server.Transport.Remote.RemoteAccessStatus? _status;
    private IReadOnlyList<string> _profileNames = [];
    private ITimer? _countdown;
    private Guid? _editorFor;
    private bool _disposed;

    public RemoteAccessViewModel(
        IRemoteAccessSettings settings,
        IClientTokenStore tokens,
        IPairingWindow pairing,
        IClipboardService clipboard,
        IConfirmationPrompt confirm,
        IReachabilityProbe probe,
        IRemoteAccessNotice notice,
        TimeProvider time,
        IProfileStore? profiles = null,
        IClientPolicyStore? policies = null,
        IOAuthClientStore? oauth = null,
        IHttpTransportSettings? http = null,
        LocalMcp.Server.Transport.Remote.RemoteAccessStatus? status = null)
    {
        _settings = settings;
        _tokens = tokens;
        _pairing = pairing;
        _clipboard = clipboard;
        _confirm = confirm;
        _probe = probe;
        _notice = notice;
        _time = time;
        _profiles = profiles;
        _policies = policies;
        _oauth = oauth;
        _http = http;
        _status = status;
        _uiContext = SynchronizationContext.Current;

        Fill(settings.Current);
        UpdatePairing();

        _settings.Changed += OnSettingsChanged;
        if (_status is not null)
        {
            _status.Changed += OnSettingsChanged;
        }

        _tokens.Changed += OnClientsChanged;
        _pairing.Changed += OnPairingChanged;
        if (_oauth is not null)
        {
            _oauth.Changed += OnClientsChanged;
        }

        if (_policies is not null)
        {
            _policies.Changed += OnClientsChanged;
        }

        if (_profiles is not null)
        {
            _profiles.Changed += OnProfilesChanged;
        }
    }

    // ---- The switch and the settings -------------------------------------------------

    /// <summary>Whether remote access is on, as stored. Changed only by <see cref="ToggleCommand"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    public partial bool IsEnabled { get; private set; }

    public string ToggleText => IsEnabled ? "Turn remote access off" : "Turn remote access on...";

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string PortText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PublicUrlText { get; set; } = string.Empty;

    /// <summary>Why the URL as typed is not usable, or null.</summary>
    [ObservableProperty]
    public partial string? PublicUrlProblem { get; private set; }

    [ObservableProperty]
    public partial string HostRewritesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string IdleMinutesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    /// <summary>The MCP endpoint a cloud client uses: the saved public URL and <c>/mcp</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloudClients), nameof(HasPublicUrl))]
    public partial string EndpointUrl { get; private set; } = PlaceholderEndpoint;

    public bool HasPublicUrl => !string.Equals(EndpointUrl, PlaceholderEndpoint, StringComparison.Ordinal);

    [ObservableProperty]
    public partial IReadOnlyList<TunnelGuide> Tunnels { get; private set; } = [];

    public IReadOnlyList<CloudClientGuide> CloudClients => RemoteSetupTexts.Clients(EndpointUrl);

    // ---- Reachability ------------------------------------------------------------------

    [ObservableProperty]
    public partial ReachabilityOutcome? Reachability { get; private set; }

    [ObservableProperty]
    public partial string? ReachabilityText { get; private set; }

    // ---- Remote clients ----------------------------------------------------------------

    public ObservableCollection<RemoteClientRow> Clients { get; } = [];

    public bool HasClients => Clients.Count > 0;

    public bool HasOAuth => _oauth is not null;

    public bool HasPolicyStore => _policies is not null;

    /// <summary>Why the stored client policies are not in use (remote clients then get nothing), or null.</summary>
    public string? PolicyProblem => _policies?.Problem;

    public bool HasPolicyProblem => PolicyProblem is not null;

    [ObservableProperty]
    public partial string NewTokenLabel { get; set; } = string.Empty;

    /// <summary>The remote token just created, shown once until hidden or the next creation.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewToken))]
    public partial string? NewTokenValue { get; private set; }

    [ObservableProperty]
    public partial string? NewTokenFor { get; private set; }

    public bool HasNewToken => NewTokenValue is not null;

    [ObservableProperty]
    public partial string? ClientMessage { get; private set; }

    [ObservableProperty]
    public partial bool ClientMessageIsError { get; private set; }

    /// <summary>The client whose policy <see cref="PolicyEditor"/> edits.</summary>
    [ObservableProperty]
    public partial RemoteClientRow? SelectedClient { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPolicyEditor))]
    public partial ClientPolicyEditorViewModel? PolicyEditor { get; private set; }

    public bool HasPolicyEditor => PolicyEditor is not null;

    [ObservableProperty]
    public partial string? PolicyMessage { get; private set; }

    [ObservableProperty]
    public partial bool PolicyMessageIsError { get; private set; }

    // ---- Pairing -----------------------------------------------------------------------

    [ObservableProperty]
    public partial bool IsPairingOpen { get; private set; }

    /// <summary>Time left in the pairing window as m:ss, or empty when it is closed.</summary>
    [ObservableProperty]
    public partial string PairingCountdown { get; private set; } = string.Empty;

    /// <summary>Reads the settings and the clients.</summary>
    public async Task LoadAsync()
    {
        Fill(_settings.Current);
        ErrorMessage = _settings.Problem;
        InfoMessage = null;
        await ReloadProfileNamesAsync().ConfigureAwait(true);
        await ReloadClientsAsync().ConfigureAwait(true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        if (_status is not null)
        {
            _status.Changed -= OnSettingsChanged;
        }

        _tokens.Changed -= OnClientsChanged;
        _pairing.Changed -= OnPairingChanged;
        if (_oauth is not null)
        {
            _oauth.Changed -= OnClientsChanged;
        }

        if (_policies is not null)
        {
            _policies.Changed -= OnClientsChanged;
        }

        if (_profiles is not null)
        {
            _profiles.Changed -= OnProfilesChanged;
        }

        StopCountdown();
    }

    /// <summary>
    /// Turns remote access on (after the data notice, the first time) or off. Off is the kill
    /// switch: it is applied at once, stops the listener and ends every remote session.
    /// </summary>
    [RelayCommand]
    private async Task ToggleAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        if (IsEnabled)
        {
            await TurnOffAsync().ConfigureAwait(true);
            return;
        }

        if (!TryBuildOptions(enabled: true, out var options))
        {
            return;
        }

        if (!_notice.IsAcknowledged)
        {
            var message =
                ClientPolicyEditorViewModel.DataLeavesNotice + "\n\n"
                + "Cloud clients will reach this app through your tunnel, using the profiles you allow each of them. Turn remote access on?";
            if (!_confirm.Confirm("Turn on remote access", message))
            {
                InfoMessage = "Remote access stays off.";
                return;
            }

            _notice.Acknowledge();
        }

        if (await SaveOptionsAsync(options).ConfigureAwait(true))
        {
            InfoMessage = "Remote access is on. Start the tunnel if it is not running, then check it below.";
        }
    }

    /// <summary>Saves the port, URL, host rewrites and idle timeout; the switch stays as it is.</summary>
    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        if (!TryBuildOptions(_settings.Current.Enabled, out var options))
        {
            return;
        }

        if (await SaveOptionsAsync(options).ConfigureAwait(true))
        {
            InfoMessage = options.Enabled
                ? "Saved. Remote sessions end if the port changed."
                : "Saved. Remote access is still off.";
        }
    }

    [RelayCommand]
    private async Task CheckReachabilityAsync()
    {
        Reachability = null;
        var typed = NormalizeUrl(PublicUrlText);
        var url = typed is not null && new RemoteAccessOptions { PublicBaseUrl = typed }.Check().Count == 0
            ? typed
            : _settings.Current.PublicBaseUrl;
        if (url is null)
        {
            ReachabilityText = "Enter the tunnel's public URL first.";
            return;
        }

        ReachabilityText = $"Checking {url} ...";
        var result = await _probe.CheckAsync(new Uri(url)).ConfigureAwait(true);
        Reachability = result.Outcome;
        ReachabilityText = result.Outcome != ReachabilityOutcome.ReachedApp && !IsEnabled
            ? result.Message + " Remote access is off, so the tunnel cannot reach the app yet."
            : result.Message;
    }

    // ---- Remote clients ----------------------------------------------------------------

    [RelayCommand]
    private async Task CreateTokenAsync()
    {
        ClientMessage = null;
        NewTokenValue = null;
        NewTokenFor = null;
        var label = NewTokenLabel.Trim();
        NewClientToken created;
        try
        {
            created = await _tokens.CreateAsync(label, ClientTokenKind.Remote).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ClientMessageIsError = true;
            ClientMessage = ex.Message;
            return;
        }

        NewTokenFor = created.Token.Label;
        NewTokenValue = created.Value;
        NewTokenLabel = string.Empty;
        ClientMessageIsError = false;
        ClientMessage = HasPolicyStore
            ? $"Remote token for '{created.Token.Label}' created. Copy it now: it is not shown again. Then choose below what it may use: it has no profiles yet."
            : $"Remote token for '{created.Token.Label}' created. Copy it now: it is not shown again.";
        await ReloadClientsAsync().ConfigureAwait(true);
        SelectedClient = Clients.FirstOrDefault(c => c.Id == created.Token.Id);
    }

    [RelayCommand]
    private void CopyNewToken()
    {
        if (NewTokenValue is not null)
        {
            Copy(NewTokenValue, "Token copied. Paste it into the client's connector settings.");
        }
    }

    [RelayCommand]
    private void HideNewToken()
    {
        NewTokenValue = null;
        NewTokenFor = null;
        ClientMessage = null;
    }

    [RelayCommand]
    private async Task RevokeAsync(RemoteClientRow? row)
    {
        if (row is null
            || !_confirm.Confirm("Revoke remote client", $"Revoke '{row.Label}'? It can no longer connect, and its session ends at once."))
        {
            return;
        }

        try
        {
            if (row.IsOAuth)
            {
                await _oauth!.RevokeAsync(row.Id).ConfigureAwait(true);
            }
            else
            {
                await _tokens.RevokeAsync(row.Id).ConfigureAwait(true);
            }

            if (_policies is not null)
            {
                await _policies.RemoveAsync(row.Id).ConfigureAwait(true);
            }

            if (NewTokenFor == row.Label)
            {
                HideNewToken();
            }

            ClientMessageIsError = false;
            ClientMessage = $"'{row.Label}' revoked.";
        }
        catch (LocalMcpException ex)
        {
            ClientMessageIsError = true;
            ClientMessage = ex.Message;
        }

        await ReloadClientsAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task SavePolicyAsync()
    {
        PolicyMessage = null;
        if (_policies is null || PolicyEditor is null || _editorFor is not { } id)
        {
            return;
        }

        var policy = PolicyEditor.TryBuild(out var error);
        if (policy is null)
        {
            PolicyMessageIsError = true;
            PolicyMessage = error;
            return;
        }

        var label = SelectedClient?.Label ?? "the client";
        try
        {
            await _policies.SaveAsync(id, policy).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            PolicyMessageIsError = true;
            PolicyMessage = ex.Message;
            return;
        }

        PolicyMessageIsError = false;
        PolicyMessage = $"Saved. '{label}' gets this from its next call.";
        await ReloadClientsAsync().ConfigureAwait(true);
    }

    /// <summary>Opens <paramref name="row"/>'s policy in the editor.</summary>
    [RelayCommand]
    private void EditPolicy(RemoteClientRow? row) => SelectedClient = row;

    // ---- Pairing -----------------------------------------------------------------------

    [RelayCommand]
    private void OpenPairing() => _pairing.Open(IPairingWindow.DefaultDuration);

    [RelayCommand]
    private void CancelPairing() => _pairing.Close();

    // ---- Copying -----------------------------------------------------------------------

    [RelayCommand]
    private void CopyEndpoint() => Copy(EndpointUrl, "URL copied.");

    [RelayCommand]
    private void CopyHeader() => Copy(HeaderLine, "Header copied. Replace <remote token> with the token.");

    [RelayCommand]
    private void CopyTunnelCommands(TunnelGuide? guide)
    {
        if (guide is not null)
        {
            Copy(guide.Commands, $"{guide.Name}: commands copied.");
        }
    }

    partial void OnPublicUrlTextChanged(string value)
    {
        var url = NormalizeUrl(value);
        PublicUrlProblem = url is null ? null : new RemoteAccessOptions { PublicBaseUrl = url }.Check().FirstOrDefault();
    }

    partial void OnSelectedClientChanged(RemoteClientRow? value)
    {
        // A list refresh (a last-used time, another client) keeps the edits in progress.
        if (value?.Id == _editorFor)
        {
            return;
        }

        PolicyMessage = null;
        _editorFor = value?.Id;
        PolicyEditor = value is null || _policies is null
            ? null
            : new ClientPolicyEditorViewModel(_policies.Get(value.Id), _profileNames);
    }

    private async Task TurnOffAsync()
    {
        _pairing.Close();
        if (await SaveOptionsAsync(_settings.Current with { Enabled = false }).ConfigureAwait(true))
        {
            InfoMessage = "Remote access is off: the listener stopped and remote sessions ended.";
        }
    }

    private async Task<bool> SaveOptionsAsync(RemoteAccessOptions options)
    {
        try
        {
            await _settings.SaveAsync(options).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = ex.Message;
            ReadSaved(_settings.Current);
            return false;
        }

        Fill(_settings.Current);
        return true;
    }

    private bool TryBuildOptions(bool enabled, out RemoteAccessOptions options)
    {
        options = new RemoteAccessOptions();
        if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            ErrorMessage = $"The port must be a whole number between {HttpTransportOptions.MinPort} and {HttpTransportOptions.MaxPort}.";
            return false;
        }

        if (!int.TryParse(IdleMinutesText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            ErrorMessage = "The idle timeout must be a whole number of minutes.";
            return false;
        }

        if (!TryParseHostRewrites(HostRewritesText, out var rewrites, out var badHost))
        {
            ErrorMessage = $"'{badHost}' is not a host name with an optional port, such as localhost:47822.";
            return false;
        }

        options = new RemoteAccessOptions
        {
            Enabled = enabled,
            Port = port,
            PublicBaseUrl = NormalizeUrl(PublicUrlText),
            AllowedHostRewrites = rewrites,
            IdleTimeout = TimeSpan.FromMinutes(minutes),
        };

        var errors = options.Check();
        if (errors.Count > 0)
        {
            ErrorMessage = string.Join(" ", errors);
            return false;
        }

        var localPort = _http?.Current.Port ?? HttpTransportOptions.DefaultPort;
        if (options.Port == localPort)
        {
            ErrorMessage = $"Port {localPort} is the local HTTP port. Use another one for remote access, e.g. {RemoteAccessOptions.DefaultPort}.";
            return false;
        }

        return true;
    }

    /// <summary>Trimmed, without a trailing slash; null when empty.</summary>
    internal static string? NormalizeUrl(string? text)
    {
        var trimmed = text?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    internal static bool TryParseHostRewrites(string text, out IReadOnlyList<string> hosts, out string? bad)
    {
        var list = new List<string>();
        bad = null;
        foreach (var part in text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!HostWithPort().IsMatch(part))
            {
                bad = part;
                hosts = [];
                return false;
            }

            if (!list.Contains(part, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(part);
            }
        }

        hosts = list;
        return true;
    }

    [GeneratedRegex(@"^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9]([A-Za-z0-9.-]{0,252}[A-Za-z0-9])?)(:[0-9]{1,5})?$", RegexOptions.CultureInvariant)]
    private static partial Regex HostWithPort();

    /// <summary>Sets the edit fields and the saved state from <paramref name="options"/>.</summary>
    private void Fill(RemoteAccessOptions options)
    {
        PortText = options.Port.ToString(CultureInfo.InvariantCulture);
        PublicUrlText = options.PublicBaseUrl ?? string.Empty;
        HostRewritesText = string.Join(", ", options.AllowedHostRewrites);
        IdleMinutesText = ((int)options.IdleTimeout.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        ReadSaved(options);
    }

    /// <summary>Sets what follows the stored settings (switch, status, URLs), leaving the edit fields alone.</summary>
    private void ReadSaved(RemoteAccessOptions options)
    {
        IsEnabled = options.Enabled;
        EndpointUrl = options.PublicBaseUrl is { } url ? url.TrimEnd('/') + HttpTransportOptions.EndpointPath : PlaceholderEndpoint;
        Tunnels = RemoteSetupTexts.Tunnels(options.Port);
        // The listener's own status (port in use, lockout) when the server runs in this process.
        StatusText = _status is not null && options.Enabled
            ? _status.Message + (_status.IsLocked(_time) ? " Locked for a few minutes after repeated failed sign-ins." : string.Empty)
            : options switch
        {
            { Enabled: true } => $"On. The remote listener on 127.0.0.1:{options.Port} and [::1]:{options.Port} accepts cloud clients arriving at {options.PublicBaseUrl}.",
            { PublicBaseUrl: null } => "Off. Set up a tunnel and enter its public URL to start.",
            _ => "Off. Cloud clients cannot connect.",
        };
    }

    private async Task ReloadProfileNamesAsync()
    {
        if (_profiles is null)
        {
            return;
        }

        try
        {
            _profileNames = [.. (await _profiles.ListAsync().ConfigureAwait(true)).Select(p => p.Name)];
        }
        catch (LocalMcpException ex)
        {
            PolicyMessageIsError = true;
            PolicyMessage = $"The profiles could not be read: {ex.Message}";
        }
    }

    private async Task ReloadClientsAsync()
    {
        var rows = new List<RemoteClientRow>();
        try
        {
            foreach (var token in await _tokens.ListAsync().ConfigureAwait(true))
            {
                if (token.Kind == ClientTokenKind.Remote)
                {
                    rows.Add(new RemoteClientRow(token, _policies?.Get(token.Id)));
                }
            }

            if (_oauth is not null)
            {
                foreach (var client in await _oauth.ListAsync().ConfigureAwait(true))
                {
                    rows.Add(new RemoteClientRow(client, _policies?.Get(client.Id)));
                }
            }
        }
        catch (LocalMcpException ex)
        {
            ClientMessageIsError = true;
            ClientMessage = ex.Message;
        }

        var selected = SelectedClient?.Id;
        Clients.Clear();
        foreach (var row in rows)
        {
            Clients.Add(row);
        }

        SelectedClient = selected is { } id ? Clients.FirstOrDefault(c => c.Id == id) : null;
        OnPropertyChanged(nameof(HasClients));
    }

    private void UpdatePairing()
    {
        IsPairingOpen = _pairing.IsOpen;
        if (IsPairingOpen)
        {
            _countdown ??= _time.CreateTimer(_ => OnUiThread(UpdateCountdown), null, CountdownStep, CountdownStep);
        }
        else
        {
            StopCountdown();
        }

        UpdateCountdown();
    }

    private void UpdateCountdown()
    {
        if (_pairing.ClosesAt is not { } closesAt)
        {
            PairingCountdown = string.Empty;
            return;
        }

        var left = closesAt - _time.GetUtcNow();
        if (left < TimeSpan.Zero)
        {
            left = TimeSpan.Zero;
        }

        // Rounded up, so the countdown shows 0:01 rather than 0:00 in its last second.
        var seconds = (int)Math.Ceiling(left.TotalSeconds);
        PairingCountdown = string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}:{seconds % 60:00}");
    }

    private void StopCountdown()
    {
        _countdown?.Dispose();
        _countdown = null;
    }

    private void Copy(string text, string message)
    {
        try
        {
            _clipboard.SetText(text);
            ClientMessageIsError = false;
            ClientMessage = message;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            ClientMessageIsError = true;
            ClientMessage = $"The clipboard is busy: {ex.Message}";
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => OnUiThread(() => ReadSaved(_settings.Current));

    private void OnClientsChanged(object? sender, EventArgs e) => OnUiThread(() =>
    {
        OnPropertyChanged(nameof(PolicyProblem));
        OnPropertyChanged(nameof(HasPolicyProblem));
        _ = ReloadClientsAsync();
    });

    private void OnProfilesChanged(object? sender, EventArgs e) => OnUiThread(() => _ = ReloadProfileNamesAsync());

    private void OnPairingChanged(object? sender, EventArgs e) => OnUiThread(UpdatePairing);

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
