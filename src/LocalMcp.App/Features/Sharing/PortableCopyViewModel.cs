using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Workspace;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Features.Sharing;

/// <summary>
/// The "Create a portable copy" dialog (PLAN 7j, WP 12E): tick what goes into the copy, name its
/// project, choose the state it starts in, see the size, and save the zip where the user chooses.
/// </summary>
internal sealed partial class PortableCopyViewModel : ObservableObject
{
    private readonly IPortableCopyExporter _exporter;
    private readonly ISavedWorkspaces _saved;
    private readonly IScriptLibrary _scripts;
    private readonly IProfileStore _profiles;
    private readonly ISharingDialogs _dialogs;
    private readonly IApiSourceStore? _apis;
    private readonly ISharedFolders? _folders;
    private readonly IPythonRuntime? _python;
    private CancellationTokenSource? _estimateCancel;
    private CancellationTokenSource? _exportCancel;
    private PortableCopyEstimate? _estimate;
    private bool _loading;

    /// <param name="apis">The API sources; without them the dialog offers no APIs.</param>
    /// <param name="folders">The shared folders; without them the dialog offers none.</param>
    /// <param name="python">The app-managed Python; offered only when it is installed.</param>
    /// <param name="project">The running copy's project, whose name is the suggestion in a portable copy.</param>
    public PortableCopyViewModel(
        IPortableCopyExporter exporter,
        ISavedWorkspaces saved,
        IScriptLibrary scripts,
        IProfileStore profiles,
        ISharingDialogs dialogs,
        IApiSourceStore? apis = null,
        ISharedFolders? folders = null,
        IPythonRuntime? python = null,
        IProjectStore? project = null)
    {
        _exporter = exporter;
        _saved = saved;
        _scripts = scripts;
        _profiles = profiles;
        _dialogs = dialogs;
        _apis = apis;
        _folders = folders;
        _python = python;
        ProjectName = CurrentProjectName(project) ?? T.Get("Sharing.PortableDefaultName");
    }

    /// <summary>Raised when the dialog should close.</summary>
    public event EventHandler? CloseRequested;

    public ObservableCollection<PackageItem> Profiles { get; } = [];

    public ObservableCollection<PackageItem> Apis { get; } = [];

    public ObservableCollection<PackageItem> Scripts { get; } = [];

    public ObservableCollection<PackageItem> SavedWorkspaces { get; } = [];

    public ObservableCollection<PackageItem> Folders { get; } = [];

    public bool ShowsApis => _apis is not null;

    public bool ShowsFolders => _folders is not null;

    /// <summary>Python is installed here, so it can go in the copy.</summary>
    [ObservableProperty]
    public partial bool ShowsPython { get; private set; }

    /// <summary>"uv 0.13.14, Python 3.14.10" under the Python tick.</summary>
    [ObservableProperty]
    public partial string? PythonDetail { get; private set; }

    /// <summary>The size of uv's cache under the packages tick, when known.</summary>
    [ObservableProperty]
    public partial string? PythonPackagesDetail { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    [NotifyPropertyChangedFor(nameof(NameProblem))]
    public partial string ProjectName { get; set; }

    /// <summary>The copy starts with everything waiting for review. The default.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadyToUse))]
    public partial bool NeedsReview { get; set; } = true;

    /// <summary>The copy starts as this one is: the other choice of <see cref="NeedsReview"/>.</summary>
    public bool ReadyToUse
    {
        get => !NeedsReview;
        set => NeedsReview = !value;
    }

    [ObservableProperty]
    public partial bool IncludeUsernames { get; set; }

    [ObservableProperty]
    public partial bool IncludeApiHeaders { get; set; } = true;

    [ObservableProperty]
    public partial bool IncludePythonRuntime { get; set; }

    /// <summary>Only with <see cref="IncludePythonRuntime"/>: unticking that unticks this.</summary>
    [ObservableProperty]
    public partial bool IncludePythonPackages { get; set; }

    /// <summary>The size before compression, or that it is being worked out, or why it is not known.</summary>
    [ObservableProperty]
    public partial string? SizeText { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsBusy { get; private set; }

    /// <summary>0 to 100 while the copy is written.</summary>
    [ObservableProperty]
    public partial double ProgressPercent { get; private set; }

    /// <summary>True when the size is not known, so the bar cannot show how far the writing is.</summary>
    [ObservableProperty]
    public partial bool ProgressUnknown { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    /// <summary>The lists and choices can be changed (not while the copy is written).</summary>
    public bool CanEdit => !IsBusy;

    /// <summary>Why the name cannot be a project's name, or null.</summary>
    public string? NameProblem =>
        ProjectStore.IsValidName(ProjectName.Trim()) ? null : T.Format("Sharing.PortableBadName", PortableLayout.MaxNameLength.ToString(CultureInfo.CurrentCulture));

    /// <summary>The running estimate, for tests to wait for.</summary>
    internal Task EstimateTask { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    public async Task LoadAsync()
    {
        ErrorMessage = null;
        _loading = true;
        try
        {
            var saved = await _saved.ListAsync().ConfigureAwait(true);
            var scripts = await _scripts.ListAsync().ConfigureAwait(true);
            var profiles = await _profiles.ListAsync().ConfigureAwait(true);
            var apis = _apis is null ? [] : await _apis.ListAsync().ConfigureAwait(true);
            var folders = _folders is null ? [] : await _folders.ListAsync().ConfigureAwait(true);

            Fill(Profiles, profiles.Select(p => new PackageItem(p.Name, SharingTexts.Kind(p.Kind) + (p.Description.Length > 0 ? " - " + SharingTexts.FirstLine(p.Description) : string.Empty))));
            Fill(Apis, apis.Select(a => new PackageItem(a.Name, SharingTexts.ApiSummary(a.Kind, a.BaseUrl) + (a.Description.Length > 0 ? " - " + SharingTexts.FirstLine(a.Description) : string.Empty))));
            Fill(Scripts, scripts.Select(s => new PackageItem(s.Name, SharingTexts.FirstLine(s.Description))));
            Fill(SavedWorkspaces, saved.Where(s => s.Problem is null).Select(s => new PackageItem(s.Name, WorkspaceDetail(s))));
            Fill(Folders, folders.Select(f => new PackageItem(f.Name, T.Get(f.Access == FolderAccess.ReadWrite ? "Folders.AccessReadWrite" : "Folders.AccessReadOnly") + " - " + f.Path)));

            var status = _python?.Status;
            ShowsPython = status?.State == PythonRuntimeState.Ready;
            PythonDetail = ShowsPython ? T.Format("Sharing.PortablePythonDetail", status!.UvVersion, status.PythonVersion) : null;
            PythonPackagesDetail = ShowsPython && status!.CacheBytes is { } cache ? T.Format("Sharing.PortablePythonPackagesDetail", ByteSize.Format(cache)) : null;
            if (!ShowsPython)
            {
                IncludePythonRuntime = false;
            }
        }
        catch (Exception ex) when (ex is LocalMcpException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = T.Format("Sharing.PortableLoadFailed", CoreText.ForUser(ex));
        }
        finally
        {
            _loading = false;
        }

        QueueEstimate();
        await EstimateTask.ConfigureAwait(true);
    }

    private bool CanCreate() => !IsBusy && NameProblem is null;

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        var name = ProjectName.Trim();
        var path = _dialogs.PickPortableCopyFile(FileName(name) + ".zip");
        if (path is null)
        {
            return;
        }

        var total = _estimate?.TotalBytes ?? 0;
        var context = SynchronizationContext.Current;
        var cancel = new CancellationTokenSource();
        _exportCancel = cancel;
        ProgressPercent = 0;
        ProgressUnknown = total <= 0;
        ProgressText = T.Get("Sharing.PortablePreparing");
        IsBusy = true;
        try
        {
            // The save dialog already asked before replacing a file.
            var result = await _exporter.ExportAsync(Request(name), path, overwrite: true, new UiProgress(context, written => ShowProgress(written, total)), cancel.Token).ConfigureAwait(true);
            InfoMessage = T.Format(
                result.PythonRuntime ? "Sharing.PortableCreatedWithPython" : "Sharing.PortableCreated",
                Path.GetFileName(result.Path),
                ByteSize.Format(result.Bytes),
                result.Profiles.ToString(CultureInfo.CurrentCulture),
                result.Apis.ToString(CultureInfo.CurrentCulture),
                result.Scripts.ToString(CultureInfo.CurrentCulture),
                result.SavedWorkspaces.ToString(CultureInfo.CurrentCulture),
                result.SharedFolders.ToString(CultureInfo.CurrentCulture));
        }
        catch (OperationCanceledException)
        {
            InfoMessage = T.Get("Sharing.PortableCancelled");
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
        }
        finally
        {
            _exportCancel = null;
            cancel.Dispose();
            ProgressText = null;
            IsBusy = false;
        }
    }

    private bool CanCancel() => IsBusy;

    /// <summary>Stops the writing; the exporter removes what it had written.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        try
        {
            _exportCancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The copy finished at the same moment.
        }
    }

    /// <summary>Closes the dialog; a copy being written is cancelled first.</summary>
    [RelayCommand]
    private void Close()
    {
        Cancel();
        _estimateCancel?.Cancel();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    partial void OnNeedsReviewChanged(bool value) => QueueEstimate();

    partial void OnIncludeUsernamesChanged(bool value) => QueueEstimate();

    partial void OnIncludeApiHeadersChanged(bool value) => QueueEstimate();

    partial void OnIncludePythonRuntimeChanged(bool value)
    {
        if (!value)
        {
            IncludePythonPackages = false;
        }

        QueueEstimate();
    }

    partial void OnIncludePythonPackagesChanged(bool value) => QueueEstimate();

    /// <summary>What is ticked now, as a request.</summary>
    private PortableCopyRequest Request(string name) => new()
    {
        ProjectName = name,
        StartState = NeedsReview ? PortableStartState.NeedsReview : PortableStartState.ReadyToUse,
        Profiles = Ticked(Profiles),
        IncludeUsernames = IncludeUsernames,
        Apis = Ticked(Apis),
        IncludeApiHeaders = IncludeApiHeaders,
        Scripts = Ticked(Scripts),
        SavedWorkspaces = Ticked(SavedWorkspaces),
        SharedFolders = Ticked(Folders),
        IncludePythonRuntime = ShowsPython && IncludePythonRuntime,
        IncludePythonPackages = ShowsPython && IncludePythonRuntime && IncludePythonPackages,
    };

    private static List<string> Ticked(IEnumerable<PackageItem> items) => items.Where(i => i.IsSelected).Select(i => i.Name).ToList();

    /// <summary>Starts a new estimate for what is ticked now; one still running is cancelled.</summary>
    private void QueueEstimate()
    {
        if (_loading)
        {
            return;
        }

        _estimateCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _estimateCancel = cancel;
        EstimateTask = EstimateAsync(cancel);
    }

    private async Task EstimateAsync(CancellationTokenSource cancel)
    {
        _estimate = null;
        SizeText = T.Get("Sharing.PortableSizeWorking");
        try
        {
            var estimate = await _exporter.EstimateAsync(Request(ProjectName.Trim()), cancel.Token).ConfigureAwait(true);
            if (!cancel.IsCancellationRequested)
            {
                _estimate = estimate;
                SizeText = T.Format(
                    "Sharing.PortableSize",
                    ByteSize.Format(estimate.TotalBytes),
                    ByteSize.Format(estimate.ProgramBytes),
                    ByteSize.Format(estimate.ProjectBytes),
                    ByteSize.Format(estimate.FilesBytes),
                    ByteSize.Format(estimate.PythonBytes));
            }
        }
        catch (OperationCanceledException)
        {
            // A newer estimate is on its way, or the dialog closed.
        }
        catch (LocalMcpException ex)
        {
            if (!cancel.IsCancellationRequested)
            {
                SizeText = T.Format("Sharing.PortableSizeFailed", CoreText.ForUser(ex));
            }
        }
        finally
        {
            if (ReferenceEquals(_estimateCancel, cancel))
            {
                _estimateCancel = null;
            }

            cancel.Dispose();
        }
    }

    private void ShowProgress(long written, long total)
    {
        if (!IsBusy)
        {
            return;
        }

        if (total > 0)
        {
            ProgressPercent = Math.Min(100d, written * 100d / total);
            ProgressText = T.Format("Sharing.PortableProgress", ByteSize.Format(written), ByteSize.Format(total));
        }
        else
        {
            ProgressText = T.Format("Sharing.PortableProgressUnknown", ByteSize.Format(written));
        }
    }

    private void Fill(ObservableCollection<PackageItem> target, IEnumerable<PackageItem> items)
    {
        var selected = target.Where(i => i.IsSelected).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in target)
        {
            old.PropertyChanged -= OnItemChanged;
        }

        target.Clear();
        foreach (var item in items)
        {
            item.IsSelected = selected.Contains(item.Name);
            item.PropertyChanged += OnItemChanged;
            target.Add(item);
        }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PackageItem.IsSelected))
        {
            QueueEstimate();
        }
    }

    private static string WorkspaceDetail(SavedWorkspaceInfo workspace)
    {
        var tables = workspace.Tables.Count == 1
            ? T.Get("Sharing.OneTable")
            : T.Format("Sharing.Tables", workspace.Tables.Count.ToString(CultureInfo.CurrentCulture));
        return tables + ", " + ByteSize.Format(workspace.SizeBytes);
    }

    private static string? CurrentProjectName(IProjectStore? project)
    {
        try
        {
            return project?.Current?.Name;
        }
        catch (LocalMcpException)
        {
            // The project file cannot be read; the user types a name.
            return null;
        }
    }

    /// <summary>A file name from the project's name: what Windows does not allow in one becomes an underscore.</summary>
    internal static string FileName(string projectName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(projectName.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return name.Length == 0 ? T.Get("Sharing.DefaultFileName") : name;
    }

    /// <summary>Hands progress to the thread the dialog lives on; without one (tests), reports at once.</summary>
    private sealed class UiProgress(SynchronizationContext? context, Action<long> apply) : IProgress<long>
    {
        public void Report(long value)
        {
            if (context is null)
            {
                apply(value);
            }
            else
            {
                context.Post(_ => apply(value), null);
            }
        }
    }
}

/// <summary>
/// The portable copy part of the Sharing page: a button that opens the dialog, or why this copy
/// of the program cannot make one.
/// </summary>
internal sealed partial class PortableCopyLauncher : ObservableObject
{
    private readonly IPortableCopyExporter _exporter;
    private readonly Func<PortableCopyViewModel> _create;
    private readonly ISharingDialogs _dialogs;

    public PortableCopyLauncher(IPortableCopyExporter exporter, Func<PortableCopyViewModel> create, ISharingDialogs dialogs)
    {
        _exporter = exporter;
        _create = create;
        _dialogs = dialogs;
    }

    /// <summary>Why a copy cannot be made here, in the UI language; null when it can.</summary>
    public string? UnavailableReason => CoreText.ForUser(_exporter.UnavailableReason);

    public bool IsAvailable => UnavailableReason is null;

    [RelayCommand]
    private void Open()
    {
        OnPropertyChanged(nameof(UnavailableReason));
        OnPropertyChanged(nameof(IsAvailable));
        if (!IsAvailable)
        {
            return;
        }

        var dialog = _create();
        _ = dialog.LoadAsync();
        _dialogs.ShowPortableCopy(dialog);
    }
}
