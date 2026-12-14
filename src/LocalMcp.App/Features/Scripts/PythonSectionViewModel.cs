using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Workspace;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Scripts;

/// <summary>
/// The "Python" section of the Scripts page (PLAN 7h): the switch that lets agents on local
/// clients run Python (off by default, turned on only after a plain warning), the state of the
/// app-managed uv and Python with Install, Repair and Clear cache, and the limits and package
/// allow-list. Without the Python services (a build without WP 10A) it says so and offers nothing.
/// </summary>
/// <remarks>
/// Create it on the UI thread: it posts the runtime's <see cref="IPythonRuntime.StatusChanged"/>
/// there, because the runtime may raise it from any thread. The view calls
/// <see cref="StartListening"/> and <see cref="StopListening"/> as it is shown and hidden.
/// </remarks>
internal sealed partial class PythonSectionViewModel : ObservableObject, IDisposable
{
    private const long MiB = 1024 * 1024;

    private readonly IPythonSettings? _settings;
    private readonly IPythonRuntime? _runtime;
    private readonly IConfirmationPrompt _confirm;
    private readonly SynchronizationContext? _uiContext;
    private bool _listening;

    public PythonSectionViewModel(IPythonSettings? settings, IPythonRuntime? runtime, IConfirmationPrompt confirm)
    {
        _settings = settings;
        _runtime = runtime;
        _confirm = confirm;
        _uiContext = SynchronizationContext.Current;
        Fill(settings?.Current ?? new PythonSettings());
        StartListening();
    }

    /// <summary>Whether the Python services are part of this build.</summary>
    public bool IsAvailable => _settings is not null && _runtime is not null;

    /// <summary>Why the section is empty, shown instead of it.</summary>
    public static string UnavailableMessage => T.Get("Scripts.PythonUnavailable");

    /// <summary>Whether agents on local clients may run Python (the stored setting).</summary>
    public bool Enabled => _settings?.Current.Enabled ?? false;

    /// <summary>"Off", "On · Ready" or "Not available", for the Python entry above the script list.</summary>
    public string SummaryText => !IsAvailable ? T.Get("Scripts.PythonSummaryUnavailable")
        : Enabled ? T.Format("Scripts.PythonSummaryOn", StateText)
        : T.Get("Scripts.PythonSummaryOff");

    /// <summary>The warning shown before Python is turned on (and on the page under the switch).</summary>
    public static string Warning => T.Get("Scripts.PythonWarning");

    // Runtime status ------------------------------------------------------------------------

    public PythonRuntimeState? State => _runtime?.Status.State;

    /// <summary>Not installed / Installing... / Ready / Failed.</summary>
    public string StateText => State switch
    {
        PythonRuntimeState.NotInstalled => T.Get("Scripts.PythonStateNotInstalled"),
        PythonRuntimeState.Installing => T.Get("Scripts.PythonStateInstalling"),
        PythonRuntimeState.Ready => T.Get("Scripts.PythonStateReady"),
        PythonRuntimeState.Failed => T.Get("Scripts.PythonStateFailed"),
        PythonRuntimeState.UpdateNeeded => T.Get("Scripts.PythonStateUpdateNeeded"),
        _ => T.Get("Scripts.PythonStateUnknown"),
    };

    public bool IsReady => State == PythonRuntimeState.Ready;

    public bool IsFailed => State == PythonRuntimeState.Failed;

    /// <summary>Why the last install or check failed, in the UI language when Core wrote it; null otherwise.</summary>
    public string? Problem => State is PythonRuntimeState.Failed or PythonRuntimeState.UpdateNeeded && _runtime?.Status.Problem is { Length: > 0 } problem
        ? CoreText.ForUser(problem)
        : null;

    /// <summary>"uv 0.13.14 · Python 3.14.10".</summary>
    public string VersionsText => _runtime?.Status is { } status
        ? T.Format("Scripts.PythonVersions", status.UvVersion, status.PythonVersion)
        : string.Empty;

    /// <summary>The size of uv's package cache, or "unknown".</summary>
    public string CacheText => _runtime?.Status.CacheBytes is { } bytes
        ? ByteSize.Format(bytes)
        : T.Get("Scripts.PythonCacheUnknown");

    /// <summary>An install, repair or cache clearing started here is running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(CanInstall), nameof(CanRepair), nameof(CanClearCache))]
    [NotifyCanExecuteChangedFor(nameof(InstallCommand), nameof(RepairCommand), nameof(ClearCacheCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>What is running ("Installing uv and Python..."), or null.</summary>
    [ObservableProperty]
    public partial string? BusyText { get; private set; }

    /// <summary>Busy here, or the runtime installs on its own (first use).</summary>
    public bool IsWorking => IsBusy || State == PythonRuntimeState.Installing;

    /// <summary>Install is offered while nothing is installed.</summary>
    public bool CanInstall => IsAvailable && !IsWorking && State is PythonRuntimeState.NotInstalled or PythonRuntimeState.UpdateNeeded;

    /// <summary>Repair is offered once something was installed or an install failed.</summary>
    public bool CanRepair => IsAvailable && !IsWorking && State is PythonRuntimeState.Ready or PythonRuntimeState.Failed;

    public bool CanClearCache => IsAvailable && !IsWorking && State == PythonRuntimeState.Ready;

    /// <summary>The last action's error (switch, runtime buttons), or null.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>Feedback after an action ("Python is ready."), or null.</summary>
    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    // Limits --------------------------------------------------------------------------------

    [ObservableProperty]
    public partial string TimeoutSecondsText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MemoryLimitDisplay))]
    public partial string MemoryLimitMiBText { get; set; } = string.Empty;

    /// <summary>Allowed packages, one per line; empty allows any.</summary>
    [ObservableProperty]
    public partial string AllowedPackagesText { get; set; } = string.Empty;

    public static string TimeoutHint => T.Format(
        "Scripts.PythonTimeoutHint",
        ((long)PythonSettings.MaxTimeout.TotalSeconds).ToString(CultureInfo.CurrentCulture),
        ((long)PythonSettings.MaxTimeout.TotalMinutes).ToString(CultureInfo.CurrentCulture),
        ((long)PythonSettings.DefaultTimeout.TotalSeconds).ToString(CultureInfo.CurrentCulture));

    public static string MemoryLimitHint => T.Format(
        "Scripts.PythonMemoryHint",
        ByteSize.Format(PythonSettings.MinMemoryLimitBytes),
        ByteSize.Format(PythonSettings.MaxMemoryLimitBytes),
        ByteSize.Format(PythonSettings.DefaultMemoryLimitBytes));

    /// <summary>"= 1 GiB" for the typed MiB, or empty.</summary>
    public string MemoryLimitDisplay =>
        long.TryParse(MemoryLimitMiBText.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var mib) && mib > 0 && mib <= long.MaxValue / MiB
            ? "= " + ByteSize.Format(mib * MiB)
            : string.Empty;

    /// <summary>Validation or save error of the limits, shown next to their Save button.</summary>
    [ObservableProperty]
    public partial string? LimitsErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? LimitsInfoMessage { get; private set; }

    // Switch --------------------------------------------------------------------------------

    /// <summary>
    /// The switch's command: turning on asks first with the warning; turning off does not. The
    /// switch shows <see cref="Enabled"/> again afterwards, whatever the answer.
    /// </summary>
    [RelayCommand]
    private async Task ToggleEnabledAsync() => await SetEnabledAsync(!Enabled).ConfigureAwait(true);

    /// <summary>Stores the switch; turning it on needs the user's confirmation.</summary>
    /// <returns>True when the setting is now <paramref name="value"/>.</returns>
    public async Task<bool> SetEnabledAsync(bool value)
    {
        ErrorMessage = null;
        InfoMessage = null;
        try
        {
            if (_settings is null || value == _settings.Current.Enabled)
            {
                return _settings is not null;
            }

            if (value && !_confirm.Confirm(T.Get("Scripts.PythonConfirmTitle"), T.Get("Scripts.PythonConfirmQuestion") + Environment.NewLine + Environment.NewLine + Warning))
            {
                return false;
            }

            try
            {
                await _settings.SaveAsync(_settings.Current with { Enabled = value }).ConfigureAwait(true);
            }
            catch (LocalMcpException ex)
            {
                ErrorMessage = T.Format("Scripts.PythonSaveFailed", CoreText.ForUser(ex));
                return false;
            }

            InfoMessage = T.Get(value ? "Scripts.PythonTurnedOn" : "Scripts.PythonTurnedOff");
            return true;
        }
        finally
        {
            // The check box toggled itself; it shows the stored value again.
            OnPropertyChanged(nameof(Enabled));
            OnPropertyChanged(nameof(SummaryText));
        }
    }

    // Runtime buttons -----------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private Task InstallAsync() => RunAsync(T.Get("Scripts.PythonInstalling"), (r, ct) => r.InstallAsync(ct), "Scripts.PythonInstalled");

    [RelayCommand(CanExecute = nameof(CanRepair))]
    private Task RepairAsync() => RunAsync(T.Get("Scripts.PythonRepairing"), (r, ct) => r.RepairAsync(ct), "Scripts.PythonRepaired");

    [RelayCommand(CanExecute = nameof(CanClearCache))]
    private Task ClearCacheAsync() => RunAsync(T.Get("Scripts.PythonClearing"), (r, ct) => r.ClearCacheAsync(ct), "Scripts.PythonCleared");

    private async Task RunAsync(string busyText, Func<IPythonRuntime, CancellationToken, Task> action, string doneKey)
    {
        if (_runtime is null || IsBusy)
        {
            return;
        }

        ErrorMessage = null;
        InfoMessage = null;
        BusyText = busyText;
        IsBusy = true;
        try
        {
            await action(_runtime, CancellationToken.None).ConfigureAwait(true);
            InfoMessage = T.Get(doneKey);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
            StatusRefreshed();
        }
    }

    // Limits --------------------------------------------------------------------------------

    [RelayCommand]
    private async Task SaveLimitsAsync()
    {
        LimitsErrorMessage = null;
        LimitsInfoMessage = null;
        if (_settings is null)
        {
            return;
        }

        if (!TryBuild(_settings.Current, out var settings, out var error))
        {
            LimitsErrorMessage = error;
            return;
        }

        var problems = settings.Check();
        if (problems.Count > 0)
        {
            LimitsErrorMessage = string.Join(Environment.NewLine, problems.Select(p => CoreText.ForUser(p)));
            return;
        }

        try
        {
            await _settings.SaveAsync(settings).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            LimitsErrorMessage = CoreText.ForUser(ex);
            return;
        }

        Fill(_settings.Current);
        LimitsInfoMessage = T.Get("Scripts.Saved");
    }

    /// <summary>Fills the limits with the defaults; saving stores them.</summary>
    [RelayCommand]
    private void ResetLimits()
    {
        var defaults = new PythonSettings();
        TimeoutSecondsText = Seconds(defaults.Timeout);
        MemoryLimitMiBText = (defaults.MemoryLimitBytes / MiB).ToString(CultureInfo.CurrentCulture);
        AllowedPackagesText = string.Empty;
        LimitsErrorMessage = null;
        LimitsInfoMessage = T.Get("Scripts.PythonDefaultsFilled");
    }

    /// <summary>
    /// Parses the form into settings based on <paramref name="current"/> (the switch stays as
    /// stored). Ranges are <see cref="PythonSettings.Check"/>'s; this checks numbers and names.
    /// </summary>
    internal bool TryBuild(PythonSettings current, out PythonSettings settings, out string? error)
    {
        var errors = new List<string>();
        var seconds = ParsePositive(TimeoutSecondsText, T.Get("Scripts.PythonTimeoutField"), errors);
        var mib = ParsePositive(MemoryLimitMiBText, T.Get("Scripts.PythonMemoryField"), errors);
        var packages = new List<string>();
        foreach (var line in AllowedPackagesText.Split('\n'))
        {
            var name = line.Trim();
            if (name.Length == 0 || name.StartsWith('#'))
            {
                continue;
            }

            if (!PackageName().IsMatch(name))
            {
                errors.Add(T.Format("Scripts.PythonBadPackage", name));
                continue;
            }

            var normalised = Normalise(name);
            if (!packages.Contains(normalised, StringComparer.Ordinal))
            {
                packages.Add(normalised);
            }
        }

        if (errors.Count > 0)
        {
            settings = current;
            error = string.Join(Environment.NewLine, errors);
            return false;
        }

        settings = current with
        {
            // Values above the range stay above it (capped so they cannot overflow) for Check() to report.
            Timeout = TimeSpan.FromSeconds(Math.Min(seconds, (long)PythonSettings.MaxTimeout.TotalSeconds + 1)),
            MemoryLimitBytes = Math.Min(mib, (PythonSettings.MaxMemoryLimitBytes / MiB) + 1) * MiB,
            AllowedPackages = packages,
        };
        error = null;
        return true;
    }

    /// <summary>A PyPI project name as PEP 503 compares it: lower case, runs of <c>-_.</c> as one <c>-</c>.</summary>
    internal static string Normalise(string name) => Separators().Replace(name.Trim(), "-").ToLowerInvariant();

    // Listening -----------------------------------------------------------------------------

    /// <summary>Follows the runtime's status and the stored settings. Called by the constructor and when the view is shown again.</summary>
    public void StartListening()
    {
        if (_listening)
        {
            return;
        }

        _listening = true;
        if (_runtime is not null)
        {
            _runtime.StatusChanged += OnStatusChanged;
        }

        if (_settings is not null)
        {
            _settings.Changed += OnSettingsChanged;
        }

        StatusRefreshed();
    }

    /// <summary>Stops following; the view calls this when it is unloaded.</summary>
    public void StopListening()
    {
        if (!_listening)
        {
            return;
        }

        _listening = false;
        if (_runtime is not null)
        {
            _runtime.StatusChanged -= OnStatusChanged;
        }

        if (_settings is not null)
        {
            _settings.Changed -= OnSettingsChanged;
        }
    }

    public void Dispose() => StopListening();

    private void OnStatusChanged(object? sender, EventArgs e) => OnUiThread(StatusRefreshed);

    private void OnSettingsChanged(object? sender, EventArgs e) => OnUiThread(() =>
    {
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(SummaryText));
    });

    private void OnUiThread(Action action)
    {
        if (_uiContext is null || SynchronizationContext.Current == _uiContext)
        {
            action();
        }
        else
        {
            _uiContext.Post(static state => ((Action)state!)(), action);
        }
    }

    /// <summary>Raises the change of everything read from the runtime's status.</summary>
    private void StatusRefreshed()
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(VersionsText));
        OnPropertyChanged(nameof(CacheText));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanRepair));
        OnPropertyChanged(nameof(CanClearCache));
        InstallCommand.NotifyCanExecuteChanged();
        RepairCommand.NotifyCanExecuteChanged();
        ClearCacheCommand.NotifyCanExecuteChanged();
    }

    private void Fill(PythonSettings settings)
    {
        TimeoutSecondsText = Seconds(settings.Timeout);
        MemoryLimitMiBText = ((settings.MemoryLimitBytes + MiB - 1) / MiB).ToString(CultureInfo.CurrentCulture);
        AllowedPackagesText = string.Join(Environment.NewLine, settings.AllowedPackages ?? []);
    }

    private static string Seconds(TimeSpan timeout) => ((long)Math.Ceiling(timeout.TotalSeconds)).ToString(CultureInfo.CurrentCulture);

    private static long ParsePositive(string text, string label, List<string> errors)
    {
        if (!long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) || value <= 0)
        {
            errors.Add(T.Format("Scripts.PythonNotPositive", label));
            return 0;
        }

        return value;
    }

    /// <summary>A valid PyPI project name (PEP 508).</summary>
    [GeneratedRegex(@"^(?:[A-Za-z0-9]|[A-Za-z0-9][A-Za-z0-9._-]*[A-Za-z0-9])$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageName();

    [GeneratedRegex(@"[-_.]+", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();
}
