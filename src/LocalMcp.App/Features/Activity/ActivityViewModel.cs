using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Scripts;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Activity;

/// <summary>A choice in the time range filter. A null span means no lower bound.</summary>
internal sealed record TimeRangeOption(string Label, TimeSpan? Span)
{
    public override string ToString() => Label;
}

/// <summary>A choice in the origin filter. A null origin means any origin.</summary>
internal sealed record OriginOption(string Label, ClientOrigin? Origin)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Activity page (SPEC 7.3): entries from <see cref="IActivityLog.QueryAsync"/> with
/// filters, and live updates from <see cref="IActivityLog.Appended"/>.
/// </summary>
/// <remarks>
/// Create it on the UI thread: it captures the current <see cref="SynchronizationContext"/>
/// and posts appended entries there, because the log raises the event on the appending
/// thread. Dispose it to stop listening.
/// </remarks>
internal sealed partial class ActivityViewModel : ObservableObject, IDisposable
{
    internal const int Limit = 500;

    private readonly IActivityLog _log;
    private readonly TimeProvider _time;
    private readonly IScriptDraftHandoff? _scriptDrafts;
    private readonly SynchronizationContext? _uiContext;
    private int _queryVersion;
    private bool _listening;
    private bool _loaded;

    /// <param name="log">The activity log.</param>
    /// <param name="time">Clock for the time range filter.</param>
    /// <param name="scriptDrafts">Opens the Scripts page for "Save as script"; without it the action is not offered.</param>
    public ActivityViewModel(IActivityLog log, TimeProvider time, IScriptDraftHandoff? scriptDrafts = null)
    {
        _log = log;
        _time = time;
        _scriptDrafts = scriptDrafts;
        _uiContext = SynchronizationContext.Current;
        SelectedTimeRange = TimeRanges[1];
        SelectedOrigin = OriginOptions[0];
        StartListening();
    }

    public IReadOnlyList<TimeRangeOption> TimeRanges { get; } =
    [
        new(T.Get("Activity.LastHour"), TimeSpan.FromHours(1)),
        new(T.Get("Activity.Last24Hours"), TimeSpan.FromDays(1)),
        new(T.Get("Activity.Last7Days"), TimeSpan.FromDays(7)),
        new(T.Get("Activity.Last30Days"), TimeSpan.FromDays(30)),
        new(T.Get("Activity.AllTime"), null),
    ];

    /// <summary>Any, or how the session reached the app (decision 0001, 4.6). Entries from before Wave 5 have no origin and show only under Any.</summary>
    public IReadOnlyList<OriginOption> OriginOptions { get; } =
    [
        new(T.Get("Activity.AnyOrigin"), null),
        new(ActivityRow.OriginText(ClientOrigin.Pipe), ClientOrigin.Pipe),
        new(ActivityRow.OriginText(ClientOrigin.Http), ClientOrigin.Http),
        new(ActivityRow.OriginText(ClientOrigin.Remote), ClientOrigin.Remote),
    ];

    public ObservableCollection<ActivityRow> Entries { get; } = [];

    /// <summary>Values seen so far, offered in the filter boxes.</summary>
    public ObservableCollection<string> ClientOptions { get; } = [];

    public ObservableCollection<string> ToolOptions { get; } = [];

    public ObservableCollection<string> ProfileOptions { get; } = [];

    [ObservableProperty]
    public partial TimeRangeOption SelectedTimeRange { get; set; }

    [ObservableProperty]
    public partial OriginOption SelectedOrigin { get; set; }

    [ObservableProperty]
    public partial string? ClientFilter { get; set; }

    [ObservableProperty]
    public partial string? ToolFilter { get; set; }

    [ObservableProperty]
    public partial string? ProfileFilter { get; set; }

    [ObservableProperty]
    public partial bool FailuresOnly { get; set; }

    [ObservableProperty]
    public partial string? TextFilter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveSelectedAsScript))]
    [NotifyCanExecuteChangedFor(nameof(SaveAsScriptCommand))]
    public partial ActivityRow? SelectedEntry { get; set; }

    /// <summary>The selected entry is a <c>run_js</c> or <c>run_python</c> call that "Save as script" can open in the Scripts page.</summary>
    public bool CanSaveSelectedAsScript => _scriptDrafts is not null && SelectedEntry is { CanSaveAsScript: true };

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>The filter the list currently shows, built from the filter fields.</summary>
    public ActivityFilter CurrentFilter => new()
    {
        From = SelectedTimeRange.Span is { } span ? _time.GetUtcNow() - span : null,
        Client = Normalize(ClientFilter),
        Origin = SelectedOrigin.Origin,
        Tool = Normalize(ToolFilter),
        Profile = Normalize(ProfileFilter),
        FailuresOnly = FailuresOnly,
        Text = Normalize(TextFilter),
        Limit = Limit,
    };

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var version = Interlocked.Increment(ref _queryVersion);
        var filter = CurrentFilter;
        IReadOnlyList<ActivityEntry> entries;
        try
        {
            entries = await _log.QueryAsync(filter).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = T.Format("Activity.ReadFailed", CoreText.ForUser(ex));
            return;
        }

        // A later refresh started meanwhile; its result wins.
        if (version != Volatile.Read(ref _queryVersion))
        {
            return;
        }

        ErrorMessage = null;
        var selectedId = SelectedEntry?.Entry.Id;
        Entries.Clear();
        foreach (var entry in entries)
        {
            Entries.Add(new ActivityRow(entry));
            RememberOptions(entry);
        }

        SelectedEntry = selectedId is { } id ? Entries.FirstOrDefault(r => r.Entry.Id == id) : null;
        UpdateStatus();
    }

    /// <summary>Loads the list and fills the filter suggestions from recent entries.</summary>
    public async Task LoadAsync()
    {
        _loaded = true;
        try
        {
            foreach (var entry in await _log.QueryAsync(new ActivityFilter { Limit = Limit }).ConfigureAwait(true))
            {
                RememberOptions(entry);
            }
        }
        catch (LocalMcpException)
        {
            // RefreshAsync reports the error.
        }

        await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>Opens the Scripts page with a new script holding the selected run_js or run_python source (SPEC 9.5).</summary>
    [RelayCommand(CanExecute = nameof(CanSaveSelectedAsScript))]
    private void SaveAsScript()
    {
        if (_scriptDrafts is null || SelectedEntry is not { CanSaveAsScript: true } row)
        {
            return;
        }

        if (!_scriptDrafts.Open(new ScriptDraft(row.Statement, row.ScriptLanguage)))
        {
            ErrorMessage = T.Get("Activity.ScriptsPageFailed");
        }
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SelectedOrigin = OriginOptions[0];
        ClientFilter = null;
        ToolFilter = null;
        ProfileFilter = null;
        TextFilter = null;
        FailuresOnly = false;
    }

    partial void OnSelectedTimeRangeChanged(TimeRangeOption value) => FilterChanged();

    partial void OnClientFilterChanged(string? value) => FilterChanged();

    partial void OnSelectedOriginChanged(OriginOption value) => FilterChanged();

    partial void OnToolFilterChanged(string? value) => FilterChanged();

    partial void OnProfileFilterChanged(string? value) => FilterChanged();

    partial void OnFailuresOnlyChanged(bool value) => FilterChanged();

    partial void OnTextFilterChanged(string? value) => FilterChanged();

    private void FilterChanged()
    {
        if (_loaded)
        {
            _ = RefreshAsync();
        }
    }

    private void OnAppended(object? sender, ActivityEntry entry)
    {
        if (_uiContext is null)
        {
            Append(entry);
        }
        else
        {
            _uiContext.Post(static state => ((Action)state!)(), (Action)(() => Append(entry)));
        }
    }

    /// <summary>Adds a live entry at the top if it passes the current filter. Runs on the UI thread.</summary>
    internal void Append(ActivityEntry entry)
    {
        if (!_listening)
        {
            return;
        }

        RememberOptions(entry);
        if (!Matches(CurrentFilter, entry) || Entries.Any(r => r.Entry.Id == entry.Id))
        {
            return;
        }

        // Newest first; an entry can arrive slightly out of order.
        var index = 0;
        while (index < Entries.Count && Entries[index].Entry.Timestamp > entry.Timestamp)
        {
            index++;
        }

        Entries.Insert(index, new ActivityRow(entry));
        while (Entries.Count > Limit)
        {
            Entries.RemoveAt(Entries.Count - 1);
        }

        UpdateStatus();
    }

    internal static bool Matches(ActivityFilter filter, ActivityEntry e) =>
        (filter.From is not { } from || e.Timestamp >= from)
        && (filter.To is not { } to || e.Timestamp <= to)
        && (filter.Client is null || string.Equals(e.Client, filter.Client, StringComparison.OrdinalIgnoreCase))
        && (filter.Origin is null || e.Origin == filter.Origin)
        && (filter.Tool is null || string.Equals(e.Tool, filter.Tool, StringComparison.OrdinalIgnoreCase))
        && (filter.Profile is null || string.Equals(e.Profile, filter.Profile, StringComparison.OrdinalIgnoreCase))
        && (!filter.FailuresOnly || e.Error is not null)
        && (filter.Text is null
            || e.Statement?.Contains(filter.Text, StringComparison.OrdinalIgnoreCase) == true
            || e.ArgumentsJson?.Contains(filter.Text, StringComparison.OrdinalIgnoreCase) == true);

    private void RememberOptions(ActivityEntry entry)
    {
        AddSorted(ClientOptions, entry.Client);
        AddSorted(ToolOptions, entry.Tool);
        AddSorted(ProfileOptions, entry.Profile);
    }

    private static void AddSorted(ObservableCollection<string> options, string? value)
    {
        if (string.IsNullOrEmpty(value) || options.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var index = 0;
        while (index < options.Count && string.Compare(options[index], value, StringComparison.OrdinalIgnoreCase) < 0)
        {
            index++;
        }

        options.Insert(index, value);
    }

    private void UpdateStatus()
    {
        var failures = Entries.Count(r => r.IsFailure);
        StatusText = Entries.Count >= Limit
            ? T.Format("Activity.StatusLimited", Limit, failures)
            : T.Format("Activity.Status", Entries.Count, failures);
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Subscribes to live updates. Called by the constructor and when the view is shown again.</summary>
    public void StartListening()
    {
        if (_listening)
        {
            return;
        }

        _listening = true;
        _log.Appended += OnAppended;
    }

    /// <summary>Unsubscribes from live updates; the view calls this when it is unloaded.</summary>
    public void StopListening()
    {
        if (!_listening)
        {
            return;
        }

        _listening = false;
        _log.Appended -= OnAppended;
    }

    public void Dispose() => StopListening();
}
