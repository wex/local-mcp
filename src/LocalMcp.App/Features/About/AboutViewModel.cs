using System.Globalization;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.App.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Features.About;

/// <summary>
/// The About page: the version, "Check for updates" and, once an update is downloaded,
/// "Restart to update" (WP 3B); links to the repository and its releases, and the
/// contributors embedded in the app (PLAN 7f). In a portable copy (PLAN 7j) it says that the copy
/// does not check for updates and how to update it by hand, and shows the project's folder and
/// its name, which can be changed here. Create it on the UI thread: it captures the current
/// <see cref="SynchronizationContext"/> to apply updater events, which arrive on any thread.
/// Call <see cref="Attach"/> when the page is shown and <see cref="Detach"/> when it goes.
/// </summary>
internal sealed partial class AboutViewModel : ObservableObject
{
    /// <summary>The status line of a development build, where updates are off.</summary>
    public static string NotInstalledText => T.Get("About.NotInstalled");

    /// <summary>The release asset a portable copy is unpacked from (build/pack.ps1).</summary>
    public const string PortableZipName = "LocalMcp-win-Portable.zip";

    /// <summary>The status line of a portable copy, which never checks for updates.</summary>
    public static string PortableText => T.Get("About.Portable");

    /// <summary>How a portable copy is updated by hand.</summary>
    public static string UpdateByHandText => T.Format("About.UpdateByHand", PortableZipName, PortableLayout.ProjectFolder);

    private readonly UpdateService _updates;
    private readonly IShellCommands _shell;
    private readonly TimeProvider _time;
    private readonly ILinkOpener? _links;
    private readonly IProjectStore? _project;
    private readonly SynchronizationContext? _uiContext;
    private bool _attached;

    /// <param name="updates">The updater.</param>
    /// <param name="shell">Exits the app for "Restart to update".</param>
    /// <param name="time">Clock and time zone for "Last checked".</param>
    /// <param name="language">The language selector; without it the page has none.</param>
    /// <param name="links">Opens the page's links; without it they do nothing.</param>
    /// <param name="contributors">The embedded contributors; without them the section is hidden.</param>
    /// <param name="paths">Where a portable copy's project is; without it no folder is shown.</param>
    /// <param name="project">The portable copy's project; without it the name is not shown and cannot be changed.</param>
    public AboutViewModel(
        UpdateService updates,
        IShellCommands shell,
        TimeProvider time,
        LanguageSelectorViewModel? language = null,
        ILinkOpener? links = null,
        ContributorCatalog? contributors = null,
        AppPaths? paths = null,
        IProjectStore? project = null)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(time);
        _updates = updates;
        _shell = shell;
        _time = time;
        _uiContext = SynchronizationContext.Current;
        Language = language;
        _links = links;
        Contributors = [.. (contributors?.Contributors ?? []).Select(c => new ContributorItem(c, this))];

        // The updater decides (from AppPaths.IsPortable), so the page and the checks cannot disagree.
        IsPortable = updates.IsPortable;
        Version = DisplayVersion(updates.InstalledVersion, IsPortable);
        if (IsPortable)
        {
            _project = project;
            ProjectFolder = paths?.ProjectDirectory;
        }

        Refresh();
        RefreshProject(resetInput: true);
    }

    /// <summary>"Version 1.2.3", or the build's version marked as a portable copy or a development build.</summary>
    public string Version { get; }

    /// <summary>Whether this is a portable copy: no update controls, and the project section is shown.</summary>
    public bool IsPortable { get; }

    /// <summary>How to update a portable copy by hand; null in an installed copy.</summary>
    public string? UpdateByHand => IsPortable ? UpdateByHandText : null;

    /// <summary>The portable copy's <c>project</c> folder, or null when it is not known or the copy is installed.</summary>
    public string? ProjectFolder { get; }

    /// <summary>Whether the project's name can be shown and changed (a portable copy with its project store).</summary>
    public bool HasProject => _project is not null;

    /// <summary>The project's saved name, or null when there is none or its file cannot be read.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameProjectCommand))]
    public partial string? ProjectName { get; private set; }

    /// <summary>The name being typed.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameProjectCommand))]
    public partial string ProjectNameInput { get; set; } = string.Empty;

    /// <summary>Why the name was refused or the project file could not be used, or null.</summary>
    [ObservableProperty]
    public partial string? ProjectError { get; private set; }

    /// <summary>Says that the new name was saved, or null.</summary>
    [ObservableProperty]
    public partial string? ProjectMessage { get; private set; }

    /// <summary>The UI language setting, or null when the page has no selector.</summary>
    public LanguageSelectorViewModel? Language { get; }

    /// <summary>The contributors, most contributions first; empty when the embedded file is missing or unreadable.</summary>
    public IReadOnlyList<ContributorItem> Contributors { get; }

    /// <summary>Whether the Contributors section is shown.</summary>
    public bool HasContributors => Contributors.Count > 0;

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
            if (_project is not null)
            {
                _project.Changed += OnProjectChanged;
            }

            Refresh();
            RefreshProject(resetInput: false);
        }
    }

    /// <summary>Stops following the updater (the page is gone).</summary>
    public void Detach()
    {
        if (_attached)
        {
            _attached = false;
            _updates.StateChanged -= OnStateChanged;
            if (_project is not null)
            {
                _project.Changed -= OnProjectChanged;
            }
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

    private bool CanRenameProject =>
        _project is not null && ProjectName is not null && !string.Equals(ProjectNameInput.Trim(), ProjectName, StringComparison.Ordinal);

    /// <summary>
    /// Saves the typed name as the project's name. A refusal (an empty or too long name, a file
    /// that cannot be written) is shown and nothing changes.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRenameProject))]
    private void RenameProject()
    {
        if (_project is null)
        {
            return;
        }

        try
        {
            _project.Rename(ProjectNameInput);
        }
        catch (LocalMcpException ex)
        {
            ProjectMessage = null;
            ProjectError = CoreText.ForUser(ex);
            return;
        }

        RefreshProject(resetInput: true);
        if (ProjectError is null)
        {
            ProjectMessage = T.Format("About.ProjectRenamed", ProjectName);
        }
    }

    [RelayCommand]
    private void OpenRepository() => TryOpen(AboutLinks.Repository);

    [RelayCommand]
    private void OpenReleases() => TryOpen(AboutLinks.Releases);

    /// <summary>
    /// Opens <paramref name="url"/> in the browser when it is one of the page's own links
    /// (<see cref="AboutLinks.IsAllowed"/>); anything else is ignored.
    /// </summary>
    /// <returns>Whether the link was handed to the browser.</returns>
    internal bool TryOpen(Uri? url)
    {
        if (_links is null || url is null || !AboutLinks.IsAllowed(url))
        {
            return false;
        }

        _links.Open(url);
        return true;
    }

    internal static string DisplayVersion(string? installedVersion, bool portable = false)
    {
        if (!portable && !string.IsNullOrWhiteSpace(installedVersion))
        {
            return T.Format("About.Version", installedVersion);
        }

        var assembly = typeof(AboutViewModel).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = informational is null
            ? assembly.GetName().Version?.ToString() ?? T.Get("About.UnknownVersion")
            : informational.Split('+')[0]; // drop the commit hash the SDK appends
        return T.Format(portable ? "About.VersionPortable" : "About.VersionDevelopment", version);
    }

    private void OnProjectChanged(object? sender, EventArgs e)
    {
        // Renamed elsewhere, or the version that opened the project was recorded: keep what is being typed.
        if (_uiContext is null || SynchronizationContext.Current == _uiContext)
        {
            RefreshProject(resetInput: false);
        }
        else
        {
            _uiContext.Post(_ => RefreshProject(resetInput: false), null);
        }
    }

    /// <summary>Reads the project's name. <paramref name="resetInput"/> also puts it in the text box.</summary>
    private void RefreshProject(bool resetInput)
    {
        if (_project is null)
        {
            return;
        }

        var previous = ProjectName;
        string? name = null;
        string? error = null;
        try
        {
            name = _project.Current?.Name;
        }
        catch (LocalMcpException ex)
        {
            // project.json cannot be read or is of a newer format; the store left it as it is.
            error = CoreText.ForUser(ex);
        }

        ProjectName = name;

        // An untouched text box follows the name; one being edited is left alone.
        if (resetInput || string.Equals(ProjectNameInput, previous ?? string.Empty, StringComparison.Ordinal))
        {
            ProjectNameInput = name ?? string.Empty;
        }

        ProjectError = error;
        if (error is not null)
        {
            ProjectMessage = null;
        }
    }

    /// <summary>"Renamed" refers to the name that was in the box; it goes when the box changes.</summary>
    partial void OnProjectNameInputChanged(string value) => ProjectMessage = null;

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
        UpdatesAvailable = state.Status is not (UpdateStatus.NotInstalled or UpdateStatus.Portable);
        IsBusy = state.Status is UpdateStatus.Checking or UpdateStatus.Downloading;
        IsUpdateReady = state.Status == UpdateStatus.ReadyToRestart;
        ErrorText = state.Error;
        StatusText = state.Status switch
        {
            UpdateStatus.NotInstalled => NotInstalledText,
            UpdateStatus.Portable => PortableText,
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
