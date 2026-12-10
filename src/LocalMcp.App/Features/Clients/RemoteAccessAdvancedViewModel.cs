using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Clients.OAuth;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// The less common remote access settings of the Clients page (PLAN 7e): the "Advanced"
/// failed-sign-in lockout values and the OAuth redirect hosts (Microsoft's documented hosts as
/// choices that are off by default, and the user's own exact hosts). Each part saves on its own
/// and keeps every other stored setting as it is; neither restarts the remote listener.
/// </summary>
internal sealed partial class RemoteAccessAdvancedViewModel : ObservableObject
{
    private readonly IRemoteAccessSettings _settings;

    /// <summary>The lockout texts as last filled from the stored settings, to tell whether the user edited them.</summary>
    private (string Max, string Window, string Lock) _filledLockout;

    public RemoteAccessAdvancedViewModel(IRemoteAccessSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        MicrosoftHosts = [.. OAuthRedirectHosts.MicrosoftChoices.Select(c => new RedirectHostChoiceRow(c, ProductText(c.Host)))];
        foreach (var row in MicrosoftHosts)
        {
            row.PropertyChanged += (_, _) => HasUnsavedHosts = true;
        }

        OwnHosts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasOwnHosts));
        Fill(settings.Current);
    }

    // ---- Lockout --------------------------------------------------------------------------

    [ObservableProperty]
    public partial string MaxFailedAuthText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FailedAuthWindowSecondsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LockMinutesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? LockoutMessage { get; private set; }

    [ObservableProperty]
    public partial bool LockoutMessageIsError { get; private set; }

    /// <summary>The defaults in a sentence, for the hint under the fields.</summary>
    public static string LockoutDefaultsText => T.Format(
        "Clients.AdvancedDefaultsHint",
        RemoteAccessOptions.DefaultMaxFailedAuth,
        (int)RemoteAccessOptions.DefaultFailedAuthWindow.TotalSeconds,
        (int)RemoteAccessOptions.DefaultLockDuration.TotalMinutes);

    // ---- Redirect hosts -------------------------------------------------------------------

    /// <summary>The built-in hosts, always allowed, for the page to show.</summary>
    public static string BuiltInHostsText => string.Join(", ", OAuthRedirectHosts.BuiltIn);

    /// <summary>Microsoft's documented hosts; ticking one adds it to the allowed hosts at the next save.</summary>
    public IReadOnlyList<RedirectHostChoiceRow> MicrosoftHosts { get; }

    /// <summary>The user's own exact hosts, as edited (saved with <see cref="SaveRedirectHostsCommand"/>).</summary>
    public ObservableCollection<string> OwnHosts { get; } = [];

    public bool HasOwnHosts => OwnHosts.Count > 0;

    [ObservableProperty]
    public partial string NewHostText { get; set; } = string.Empty;

    /// <summary>Whether the hosts were changed since they were last saved or loaded.</summary>
    [ObservableProperty]
    public partial bool HasUnsavedHosts { get; private set; }

    [ObservableProperty]
    public partial string? HostsMessage { get; private set; }

    [ObservableProperty]
    public partial bool HostsMessageIsError { get; private set; }

    /// <summary>Reads the stored settings into both parts, discarding edits.</summary>
    public void Fill(RemoteAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        FillLockout(options);
        FillHosts(options);
    }

    /// <summary>
    /// The stored settings changed elsewhere (another save, the tunnel learning its URL): a part
    /// the user is not editing follows them.
    /// </summary>
    public void OnStoredChanged(RemoteAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if ((MaxFailedAuthText, FailedAuthWindowSecondsText, LockMinutesText) == _filledLockout)
        {
            FillLockout(options);
        }

        if (!HasUnsavedHosts)
        {
            FillHosts(options);
        }
    }

    /// <summary>
    /// Why <paramref name="text"/> cannot be added as an own host, or null; <paramref name="host"/>
    /// is the host as it would be stored (lower case; the host of a pasted <c>https://</c> URL).
    /// </summary>
    internal string? CheckNewHost(string? text, out string host)
    {
        var normalized = host = NormalizeHost(text);
        if (host.Length == 0)
        {
            return T.Get("Clients.RedirectHostsEnterHost");
        }

        if (!RemoteAccessOptions.IsRedirectHostName(host))
        {
            return T.Format("Clients.RedirectHostsInvalid", host);
        }

        if (OAuthRedirectHosts.IsBuiltIn(host))
        {
            return T.Format("Clients.RedirectHostsAlreadyBuiltIn", host);
        }

        if (MicrosoftHosts.Any(c => string.Equals(c.Host, normalized, StringComparison.Ordinal)))
        {
            return T.Format("Clients.RedirectHostsUseChoice", host);
        }

        if (OwnHosts.Contains(host, StringComparer.Ordinal))
        {
            return T.Format("Clients.RedirectHostsDuplicate", host);
        }

        if (WantedHosts().Count >= RemoteAccessOptions.MaxExtraRedirectHosts)
        {
            return T.Format("Clients.RedirectHostsTooMany", RemoteAccessOptions.MaxExtraRedirectHosts);
        }

        return null;
    }

    /// <summary>
    /// Trimmed and in lower case; a pasted <c>https://</c> URL gives its host (the rules then
    /// still refuse a port). Anything else is returned as typed, for the error to name.
    /// </summary>
    internal static string NormalizeHost(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.IsDefaultPort
            && uri.UserInfo.Length == 0)
        {
            return uri.IdnHost.ToLowerInvariant();
        }

        return trimmed.ToLowerInvariant();
    }

    [RelayCommand]
    private async Task SaveLockoutAsync()
    {
        LockoutMessage = null;
        var errors = new List<string>();
        if (!TryParse(MaxFailedAuthText, out var max) || max is < RemoteAccessOptions.MinMaxFailedAuth or > RemoteAccessOptions.MaxMaxFailedAuth)
        {
            errors.Add(T.Format("Clients.AdvancedMaxFailedError", RemoteAccessOptions.MinMaxFailedAuth, RemoteAccessOptions.MaxMaxFailedAuth));
        }

        var minWindow = (int)RemoteAccessOptions.MinFailedAuthWindow.TotalSeconds;
        var maxWindow = (int)RemoteAccessOptions.MaxFailedAuthWindow.TotalSeconds;
        if (!TryParse(FailedAuthWindowSecondsText, out var seconds) || seconds < minWindow || seconds > maxWindow)
        {
            errors.Add(T.Format("Clients.AdvancedWindowError", minWindow, maxWindow));
        }

        var minLock = (int)RemoteAccessOptions.MinLockDuration.TotalMinutes;
        var maxLock = (int)RemoteAccessOptions.MaxLockDuration.TotalMinutes;
        if (!TryParse(LockMinutesText, out var minutes) || minutes < minLock || minutes > maxLock)
        {
            errors.Add(T.Format("Clients.AdvancedLockError", minLock, maxLock));
        }

        if (errors.Count > 0)
        {
            LockoutMessageIsError = true;
            LockoutMessage = string.Join(" ", errors);
            return;
        }

        var options = _settings.Current with
        {
            MaxFailedAuth = max,
            FailedAuthWindow = TimeSpan.FromSeconds(seconds),
            LockDuration = TimeSpan.FromMinutes(minutes),
        };
        if (await TrySaveAsync(options, message => (LockoutMessageIsError, LockoutMessage) = (true, message)).ConfigureAwait(true))
        {
            FillLockout(_settings.Current);
            LockoutMessageIsError = false;
            LockoutMessage = T.Get("Clients.AdvancedSaved");
        }
    }

    /// <summary>Puts the default values in the fields; they are stored at the next save.</summary>
    [RelayCommand]
    private void RestoreLockoutDefaults()
    {
        var defaults = new RemoteAccessOptions();
        MaxFailedAuthText = defaults.MaxFailedAuth.ToString(CultureInfo.InvariantCulture);
        FailedAuthWindowSecondsText = ((int)defaults.FailedAuthWindow.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        LockMinutesText = ((int)defaults.LockDuration.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        LockoutMessage = null;
    }

    [RelayCommand]
    private void AddHost()
    {
        if (CheckNewHost(NewHostText, out var host) is { } problem)
        {
            HostsMessageIsError = true;
            HostsMessage = problem;
            return;
        }

        OwnHosts.Add(host);
        NewHostText = string.Empty;
        HasUnsavedHosts = true;
        HostsMessage = null;
    }

    [RelayCommand]
    private void RemoveHost(string? host)
    {
        if (host is not null && OwnHosts.Remove(host))
        {
            HasUnsavedHosts = true;
            HostsMessage = null;
        }
    }

    [RelayCommand]
    private async Task SaveRedirectHostsAsync()
    {
        HostsMessage = null;
        var wanted = WantedHosts();
        if (wanted.Count > RemoteAccessOptions.MaxExtraRedirectHosts)
        {
            HostsMessageIsError = true;
            HostsMessage = T.Format("Clients.RedirectHostsTooMany", RemoteAccessOptions.MaxExtraRedirectHosts);
            return;
        }

        var removed = _settings.Current.ExtraRedirectHosts.Except(wanted, StringComparer.Ordinal).Any();
        if (await TrySaveAsync(_settings.Current with { ExtraRedirectHosts = wanted }, message => (HostsMessageIsError, HostsMessage) = (true, message)).ConfigureAwait(true))
        {
            FillHosts(_settings.Current);
            HostsMessageIsError = false;
            HostsMessage = removed ? T.Get("Clients.RedirectHostsSavedRemoved") : T.Get("Clients.RedirectHostsSaved");
        }
    }

    /// <summary>The hosts to store: the ticked Microsoft hosts in list order, then the own hosts.</summary>
    private List<string> WantedHosts() =>
        [.. MicrosoftHosts.Where(c => c.IsSelected).Select(c => c.Host), .. OwnHosts];

    private async Task<bool> TrySaveAsync(RemoteAccessOptions options, Action<string> fail)
    {
        try
        {
            await _settings.SaveAsync(options).ConfigureAwait(true);
            return true;
        }
        catch (LocalMcpException ex)
        {
            fail(CoreText.ForUser(ex));
            return false;
        }
    }

    private void FillLockout(RemoteAccessOptions options)
    {
        MaxFailedAuthText = options.MaxFailedAuth.ToString(CultureInfo.InvariantCulture);
        FailedAuthWindowSecondsText = ((int)options.FailedAuthWindow.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        LockMinutesText = ((int)options.LockDuration.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        _filledLockout = (MaxFailedAuthText, FailedAuthWindowSecondsText, LockMinutesText);
    }

    private void FillHosts(RemoteAccessOptions options)
    {
        var stored = options.ExtraRedirectHosts;
        foreach (var row in MicrosoftHosts)
        {
            row.IsSelected = stored.Contains(row.Host, StringComparer.Ordinal);
        }

        OwnHosts.Clear();
        foreach (var host in stored.Where(h => !MicrosoftHosts.Any(c => string.Equals(c.Host, h, StringComparison.Ordinal))))
        {
            OwnHosts.Add(host);
        }

        HasUnsavedHosts = false;
    }

    private static bool TryParse(string text, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);

    /// <summary>The product of a Microsoft host in the UI language.</summary>
    private static string ProductText(string host) => host switch
    {
        "global.consent.azure-apim.net" => T.Get("Clients.RedirectHostsCopilotStudio"),
        "teams.microsoft.com" => T.Get("Clients.RedirectHostsM365"),
        _ => host,
    };
}

/// <summary>One of Microsoft's documented redirect hosts, as a check box.</summary>
internal sealed partial class RedirectHostChoiceRow : ObservableObject
{
    public RedirectHostChoiceRow(RedirectHostChoice choice, string product)
    {
        ArgumentNullException.ThrowIfNull(choice);
        Choice = choice;
        Product = product;
    }

    public RedirectHostChoice Choice { get; }

    public string Host => Choice.Host;

    /// <summary>The product, in the UI language.</summary>
    public string Product { get; }

    public string RedirectUriText => T.Format("Clients.RedirectHostsRedirectUri", Choice.RedirectUri);

    public string DocumentationText => T.Format("Clients.RedirectHostsDocumentation", Choice.Documentation.AbsoluteUri);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}
