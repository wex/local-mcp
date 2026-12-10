using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.Core.Contracts;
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
    public const string OpenSessionsNote =
        "Changes apply to workspaces created after you save. Sessions that already have a workspace keep its settings until they end.";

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
    public partial string FolderUsage { get; private set; } = "Calculating...";

    public string WorkspacesFolder => _paths.WorkspacesDirectory;

    public string MemoryLimitHint =>
        $"Between {WorkspaceSettingsRules.FormatBytes(WorkspaceSettingsRules.MinMemoryLimitBytes)} and this computer's memory ({WorkspaceSettingsRules.FormatBytes(_rules.PhysicalMemoryBytes)}). The limit is per workspace, so several sessions together can use a multiple of it. Above it DuckDB spills to disk in the workspaces folder.";

    public string ThreadsHint =>
        $"1 to {_rules.ProcessorCount.ToString(CultureInfo.CurrentCulture)} (this computer's logical processors). More threads make large queries faster but leave less for other programs.";

    public static string MaxSizeHint =>
        $"At least {WorkspaceSettingsRules.FormatBytes(WorkspaceSettingsRules.MinMaxBytesPerWorkspace)}. A load, import or query that would make one workspace file larger fails with LIMIT_EXCEEDED.";

    public const string QueryLimitsHint =
        "workspace_query results go into the agent's context, like db_query results, so they are kept small. Agents can ask for less, never more. Large results belong in a table or an export.";

    public const string FileTimeoutHint =
        "How long one workspace_import, workspace_export, workspace_save or workspace_open may take.";

    public static string SavedMaxSizeHint =>
        $"At least {WorkspaceSettingsRules.FormatBytes(WorkspaceSettingsRules.MinMaxBytesSavedWorkspaces)}, for all saved workspaces together. A workspace_save that would go above it fails with LIMIT_EXCEEDED, and the agent is told to ask you to delete some.";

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
            ErrorMessage = ex.Message;
            ReadFileStatus();
            return;
        }

        Fill(_settings.Current);
        ReadFileStatus();
        InfoMessage = "Saved. New workspaces use these settings; open sessions keep theirs until they end.";
    }

    [RelayCommand]
    private void ResetToDefaults()
    {
        Fill(_rules.Defaults());
        ErrorMessage = null;
        InfoMessage = "The defaults are filled in. Click Save to use them.";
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
                return "Empty (no workspaces).";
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
                0 when bytes == 0 => "Empty (no workspaces).",
                1 => $"{WorkspaceSettingsRules.FormatBytes(bytes)} in 1 workspace.",
                _ => $"{WorkspaceSettingsRules.FormatBytes(bytes)} in {workspaces.ToString(CultureInfo.CurrentCulture)} workspaces.",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Unknown ({ex.Message})";
        }
    }

    private void ReadFileStatus()
    {
        var file = _settings as IWorkspaceSettingsFile;
        FileProblem = file?.Problem;
        Adjustment = file?.Adjustment;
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
        var memoryMiB = ParsePositive(MemoryLimitMiBText, "Memory limit (MiB)", errors, long.MaxValue / MiB);
        var threads = ParsePositive(ThreadsText, "Threads", errors, int.MaxValue);
        var maxSizeMiB = ParsePositive(MaxSizeMiBText, "Size cap (MiB)", errors, long.MaxValue / MiB);
        var rows = ParsePositive(QueryMaxRowsText, "Max rows", errors, int.MaxValue);
        var kib = ParsePositive(QueryMaxKiBText, "Max result size (KiB)", errors, long.MaxValue / KiB);
        var seconds = ParsePositive(QueryTimeoutSecondsText, "Query timeout (seconds)", errors, MaxTimeoutSeconds);
        var minutes = ParsePositive(FileTimeoutMinutesText, "Import and export timeout (minutes)", errors, MaxTimeoutSeconds / 60);
        var savedMiB = ParsePositive(SavedMaxSizeMiBText, "Saved workspaces size cap (MiB)", errors, long.MaxValue / MiB);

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
            errors.Add($"{label} must be a whole number greater than 0.");
            return 0;
        }

        if (value > max)
        {
            errors.Add($"{label} can be at most {max.ToString("N0", CultureInfo.CurrentCulture)}.");
            return 0;
        }

        return value;
    }

    /// <summary>"= 10 GiB" for a value in <paramref name="unit"/>s, or empty when the text is not a number.</summary>
    private static string Describe(string text, long unit) =>
        long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) && value > 0 && value <= long.MaxValue / unit
            ? $"= {WorkspaceSettingsRules.FormatBytes(value * unit)}"
            : string.Empty;

    private static long DivideRoundingUp(long value, long unit) => (value + unit - 1) / unit;

    private static string Format(long value) => value.ToString(CultureInfo.CurrentCulture);
}
