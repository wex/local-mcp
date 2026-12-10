using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;

namespace LocalMcp.App.Features.Workspace;

/// <summary>
/// The Workspace page (SPEC 9.2): the DuckDB memory limit, threads and size cap of each
/// session's workspace, the <c>workspace_query</c> result limits, the import/export timeout and
/// the total size cap of the saved workspaces, which are listed below the form
/// (<see cref="Saved"/>). The form holds text; the store validates and its messages are shown
/// next to the form.
/// </summary>
internal sealed partial class WorkspaceSettingsViewModel : ObservableObject
{
    private const long KiB = 1024;
    private const long MiB = 1024 * KiB;

    /// <summary>The longest timeout the store accepts, in seconds (about 24.8 days).</summary>
    private static readonly long MaxTimeoutSeconds = (long)WorkspaceSettingsRules.MaxTimeout.TotalSeconds;

    private readonly IWorkspaceSettings _settings;
    private readonly WorkspaceSettingsRules _rules;
    private readonly AppPaths _paths;

    public WorkspaceSettingsViewModel(IWorkspaceSettings settings, WorkspaceSettingsRules rules, AppPaths paths)
    {
        _settings = settings;
        _rules = rules;
        _paths = paths;
        Fill(rules.Defaults());
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MemoryLimitDisplay))]
    public partial string MemoryLimitMiBText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ThreadsText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxSizeDisplay))]
    public partial string MaxSizeMiBText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QueryMaxRowsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QueryMaxKiBText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QueryTimeoutSecondsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FileTimeoutMinutesText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SavedMaxSizeDisplay))]
    public partial string SavedMaxSizeMiBText { get; set; } = string.Empty;

    /// <summary>The saved workspaces list; null when the page is built without it.</summary>
    public SavedWorkspacesViewModel? Saved { get; set; }

    /// <summary>Why the settings file is not used (defaults in effect), or null.</summary>
    [ObservableProperty]
    public partial string? FileProblem { get; private set; }

    /// <summary>Stored values lowered to fit this computer, or null.</summary>
    [ObservableProperty]
    public partial string? Adjustment { get; private set; }

    /// <summary>Validation or save error, shown next to the buttons.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    /// <summary>Disk space the workspaces use now, e.g. "1.2 GiB in 2 workspaces".</summary>
    [ObservableProperty]
    public partial string FolderUsage { get; private set; } = T.Get("Workspace.Calculating");

    public string WorkspacesFolder => _paths.WorkspacesDirectory;

    public string MemoryLimitHint =>
        T.Format("Workspace.MemoryLimitHint", ByteSize.Format(WorkspaceSettingsRules.MinMemoryLimitBytes), ByteSize.Format(_rules.PhysicalMemoryBytes));

    public string ThreadsHint => T.Format("Workspace.ThreadsHint", _rules.ProcessorCount);

    public static string MaxSizeHint => T.Format("Workspace.MaxSizeHint", ByteSize.Format(WorkspaceSettingsRules.MinMaxBytesPerWorkspace));

    public static string SavedMaxSizeHint => T.Format("Workspace.SavedMaxSizeHint", ByteSize.Format(WorkspaceSettingsRules.MinMaxBytesSavedWorkspaces));

    public string SavedMaxSizeDisplay => Describe(SavedMaxSizeMiBText, MiB);

    public string MemoryLimitDisplay => Describe(MemoryLimitMiBText, MiB);

    public string MaxSizeDisplay => Describe(MaxSizeMiBText, MiB);

    /// <summary>Fills the form from the stored settings and measures the workspaces folder.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        Fill(_settings.Current);
        ReadFileStatus();
        ErrorMessage = null;
        InfoMessage = null;
        await RefreshUsageAsync().ConfigureAwait(true);
        if (Saved is { } saved)
        {
            await saved.LoadAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        if (!TryBuild(out var options, out var error))
        {
            ErrorMessage = error;
            return;
        }

        try
        {
            await _settings.SaveAsync(options).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
            ReadFileStatus();
            return;
        }

        Fill(_settings.Current);
        ReadFileStatus();
        InfoMessage = T.Get("Workspace.Saved");
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        Fill(_rules.Defaults());
        ErrorMessage = null;
        InfoMessage = T.Get("Workspace.DefaultsFilled");
    }

    /// <summary>Recomputes <see cref="FolderUsage"/>.</summary>
    [RelayCommand]
    public async Task RefreshUsageAsync()
    {
        var directory = _paths.WorkspacesDirectory;
        FolderUsage = await Task.Run(() => MeasureFolder(directory)).ConfigureAwait(true);
    }

    internal static string MeasureFolder(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return T.Get("Workspace.Empty");
            }

            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            long bytes = 0;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", options))
            {
                try
                {
                    bytes += file.Length;
                }
                catch (IOException)
                {
                    // Deleted while counting.
                }
            }

            var workspaces = Directory.GetDirectories(directory).Length;
            return workspaces switch
            {
                0 when bytes == 0 => T.Get("Workspace.Empty"),
                1 => T.Format("Workspace.InOneWorkspace", ByteSize.Format(bytes)),
                _ => T.Format("Workspace.InWorkspaces", ByteSize.Format(bytes), workspaces),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return T.Format("Workspace.UnknownWithReason", ex.Message);
        }
    }

    private void ReadFileStatus()
    {
        var file = _settings as IWorkspaceSettingsFile;
        FileProblem = CoreText.ForUser(file?.Problem);
        Adjustment = CoreText.ForUser(file?.Adjustment);
    }

    private void Fill(WorkspaceOptions options)
    {
        MemoryLimitMiBText = Format(DivideRoundingUp(options.MemoryLimitBytes, MiB));
        ThreadsText = Format(options.Threads);
        MaxSizeMiBText = Format(DivideRoundingUp(options.MaxBytesPerWorkspace, MiB));
        QueryMaxRowsText = Format(options.QueryLimits.MaxRows);
        QueryMaxKiBText = Format(DivideRoundingUp(options.QueryLimits.MaxBytes, KiB));
        QueryTimeoutSecondsText = Format((long)Math.Ceiling(options.QueryLimits.Timeout.TotalSeconds));
        FileTimeoutMinutesText = Format((long)Math.Ceiling(options.FileTimeout.TotalMinutes));
        SavedMaxSizeMiBText = Format(DivideRoundingUp(options.MaxBytesSavedWorkspaces, MiB));
    }

    /// <summary>Parses the form. Range checks beyond "a positive whole number" are the store's.</summary>
    internal bool TryBuild(out WorkspaceOptions options, out string? error)
    {
        var errors = new List<string>();
        var memoryMiB = ParsePositive(MemoryLimitMiBText, T.Get("Workspace.MemoryLimitField"), errors, long.MaxValue / MiB);
        var threads = ParsePositive(ThreadsText, T.Get("Workspace.ThreadsField"), errors, int.MaxValue);
        var maxSizeMiB = ParsePositive(MaxSizeMiBText, T.Get("Workspace.SizeCapField"), errors, long.MaxValue / MiB);
        var rows = ParsePositive(QueryMaxRowsText, T.Get("Workspace.MaxRowsField"), errors, int.MaxValue);
        var kib = ParsePositive(QueryMaxKiBText, T.Get("Workspace.MaxResultSizeField"), errors, long.MaxValue / KiB);
        var seconds = ParsePositive(QueryTimeoutSecondsText, T.Get("Workspace.QueryTimeoutField"), errors, MaxTimeoutSeconds);
        var minutes = ParsePositive(FileTimeoutMinutesText, T.Get("Workspace.FileTimeoutField"), errors, MaxTimeoutSeconds / 60);
        var savedMiB = ParsePositive(SavedMaxSizeMiBText, T.Get("Workspace.SavedSizeCapField"), errors, long.MaxValue / MiB);

        if (errors.Count > 0)
        {
            options = _settings.Current;
            error = string.Join(Environment.NewLine, errors);
            return false;
        }

        options = new WorkspaceOptions
        {
            MemoryLimitBytes = memoryMiB * MiB,
            Threads = (int)threads,
            MaxBytesPerWorkspace = maxSizeMiB * MiB,
            QueryLimits = new QueryLimits((int)rows, kib * KiB, TimeSpan.FromSeconds(seconds)),
            FileTimeout = TimeSpan.FromMinutes(minutes),
            MaxBytesSavedWorkspaces = savedMiB * MiB,
        };
        error = null;
        return true;
    }

    private static long ParsePositive(string text, string label, List<string> errors, long max)
    {
        if (!long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) || value <= 0)
        {
            errors.Add(T.Format("Workspace.NotPositive", label));
            return 0;
        }

        if (value > max)
        {
            errors.Add(T.Format("Workspace.TooLarge", label, max.ToString("N0", CultureInfo.CurrentCulture)));
            return 0;
        }

        return value;
    }

    /// <summary>"= 10 GiB" for a value in <paramref name="unit"/>s, or empty when the text is not a number.</summary>
    private static string Describe(string text, long unit) =>
        long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) && value > 0 && value <= long.MaxValue / unit
            ? "= " + ByteSize.Format(value * unit)
            : string.Empty;

    private static long DivideRoundingUp(long value, long unit) => (value + unit - 1) / unit;

    private static string Format(long value) => value.ToString(CultureInfo.CurrentCulture);
}
