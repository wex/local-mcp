using System.Globalization;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Features.About;

/// <summary>
/// The About page: the version, "Check for updates" and, once an update is downloaded,
/// "Restart to update" (WP 3B). Create it on the UI thread: it captures the current
/// <see cref="SynchronizationContext"/> to apply updater events, which arrive on any thread.
/// Call <see cref="Attach"/> when the page is shown and <see cref="Detach"/> when it goes.
/// </summary>
internal sealed partial class AboutViewModel : ObservableObject
{
    /// <summary>The status line of a development build, where updates are off.</summary>
    public static string NotInstalledText => T.Get("About.NotInstalled");

    private readonly UpdateService _updates;
    private readonly IShellCommands _shell;
    private readonly TimeProvider _time;
    private readonly SynchronizationContext? _uiContext;
    private bool _attached;

    /// <param name="updates">The updater.</param>
    /// <param name="shell">Exits the app for "Restart to update".</param>
    /// <param name="time">Clock and time zone for "Last checked".</param>
    /// <param name="language">The language selector; without it the page has none.</param>
    public AboutViewModel(UpdateService updates, IShellCommands shell, TimeProvider time, LanguageSelectorViewModel? language = null)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(time);
        _updates = updates;
        _shell = shell;
        _time = time;
        _uiContext = SynchronizationContext.Current;
        Language = language;
        Version = DisplayVersion(updates.InstalledVersion);
        Refresh();
    }

    /// <summary>"Version 1.2.3", or the build's version marked as a development build.</summary>
    public string Version { get; }

    /// <summary>The UI language setting, or null when the page has no selector.</summary>
    public LanguageSelectorViewModel? Language { get; }

    /// <summary>Whether the update controls are shown at all (false in development builds).</summary>
    [ObservableProperty]
    public partial bool UpdatesAvailable { get; private set; }

    /// <summary>One line on where the updater stands.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>Why the last check failed, or null.</summary>
    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestartToUpdateCommand))]
    public partial bool IsUpdateReady { get; private set; }

    /// <summary>Starts following the updater (the page is shown).</summary>
    public void Attach()
    {
        if (!_attached)
        {
            _attached = true;
            _updates.StateChanged += OnStateChanged;
            Refresh();
        }
    }

    /// <summary>Stops following the updater (the page is gone).</summary>
    public void Detach()
    {
        if (_attached)
        {
            _attached = false;
            _updates.StateChanged -= OnStateChanged;
        }
    }

    private bool CanCheck => UpdatesAvailable && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckForUpdatesAsync() => _updates.CheckNowAsync();

    [RelayCommand(CanExecute = nameof(IsUpdateReady))]
    private void RestartToUpdate()
    {
        if (_updates.PrepareRestart() is not null)
        {
            Refresh(); // shows the error
            return;
        }

        // The updater waits for this process to end, installs and starts the new version.
        _shell.Exit();
    }

    internal static string DisplayVersion(string? installedVersion)
    {
        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            return T.Format("About.Version", installedVersion);
        }

        var assembly = typeof(AboutViewModel).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = informational is null
            ? assembly.GetName().Version?.ToString() ?? T.Get("About.UnknownVersion")
            : informational.Split('+')[0]; // drop the commit hash the SDK appends
        return T.Format("About.VersionDevelopment", version);
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_uiContext is null || SynchronizationContext.Current == _uiContext)
        {
            Refresh();
        }
        else
        {
            _uiContext.Post(_ => Refresh(), null);
        }
    }

    private void Refresh()
    {
        var state = _updates.State;
        UpdatesAvailable = state.Status != UpdateStatus.NotInstalled;
        IsBusy = state.Status is UpdateStatus.Checking or UpdateStatus.Downloading;
        IsUpdateReady = state.Status == UpdateStatus.ReadyToRestart;
        ErrorText = state.Error;
        StatusText = state.Status switch
        {
            UpdateStatus.NotInstalled => NotInstalledText,
            UpdateStatus.Idle => T.Get("About.Idle"),
            UpdateStatus.Checking => T.Get("About.Checking"),
            UpdateStatus.UpToDate => T.Format("About.UpToDate", FormatTime(state.LastChecked)),
            UpdateStatus.Downloading => T.Format("About.Downloading", state.NewVersion),
            UpdateStatus.ReadyToRestart => T.Format("About.ReadyToRestart", state.NewVersion),
            UpdateStatus.Failed => T.Format("About.LastChecked", FormatTime(state.LastChecked)),
            _ => string.Empty,
        };
    }

    private string FormatTime(DateTimeOffset? time) =>
        time is { } t
            ? TimeZoneInfo.ConvertTime(t, _time.LocalTimeZone).ToString("g", CultureInfo.CurrentCulture)
            : T.Get("About.Never");
}
