using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Scripts;

/// <summary>A saved script as the list shows it.</summary>
internal sealed record ScriptListItem(SavedScript Script)
{
    public Guid Id => Script.Id;

    public string Name => Script.Name;

    /// <summary>First line of the description.</summary>
    public string DescriptionPreview
    {
        get
        {
            var text = Script.Description.Trim();
            var end = text.IndexOfAny(['\r', '\n']);
            return end < 0 ? text : text[..end];
        }
    }

    public bool EnabledForAgents => Script.EnabledForAgents;

    public bool AllowWritesWithoutAsking => Script.AllowWritesWithoutAsking;

    /// <summary>"JavaScript" or "Python".</summary>
    public string LanguageText => Script.Language.ToString();

    public bool IsPython => Script.Language == ScriptLanguage.Python;

    /// <summary>A Python script the user marked to run without the approval prompt.</summary>
    public bool RunWithoutAsking => Script.Language == ScriptLanguage.Python && Script.RunWithoutAsking;

    public bool NeedsReview => Script.NeedsReview;

    /// <summary>"Disabled for agents" is shown only for a reviewed script: "Needs review" says more.</summary>
    public bool ShowDisabled => !Script.EnabledForAgents && !Script.NeedsReview;

    public string UpdatedText => Script.Updated == default
        ? string.Empty
        : T.Format("Scripts.Updated", Script.Updated.ToLocalTime());
}

/// <summary>
/// The Scripts page (SPEC 9.5): saved scripts on the left, an editor on the right. Agents can
/// list and run these scripts but never change them; this page is the only place that does.
/// A script that needs review (PLAN 7e) opens in a read-only review instead of the editor.
/// The Python settings (PLAN 7h) open on the right as well, from their entry above the list.
/// </summary>
internal sealed partial class ScriptsViewModel : ObservableObject
{
    internal static string DraftNotice => T.Get("Scripts.DraftNotice");

    internal static string PythonDraftNotice => T.Get("Scripts.DraftNoticePython");

    private readonly IScriptLibrary _library;
    private readonly IConfirmationPrompt _confirm;
    private readonly IPythonRuntime? _python;
    private IReadOnlyList<SavedScript> _all = [];
    private bool _suppressOpen;

    /// <param name="library">The saved scripts.</param>
    /// <param name="confirm">Yes/no questions.</param>
    /// <param name="pythonSettings">The Python settings; null in a build without WP 10A.</param>
    /// <param name="pythonRuntime">The app-managed Python; null in a build without WP 10A.</param>
    public ScriptsViewModel(IScriptLibrary library, IConfirmationPrompt confirm, IPythonSettings? pythonSettings = null, IPythonRuntime? pythonRuntime = null)
    {
        _library = library;
        _confirm = confirm;
        _python = pythonRuntime;
        Python = new PythonSectionViewModel(pythonSettings, pythonRuntime, confirm);
    }

    /// <summary>The Python section: the switch, the runtime and the limits.</summary>
    public PythonSectionViewModel Python { get; }

    /// <summary>The right-hand side shows the Python section.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial bool IsPythonOpen { get; private set; }

    /// <summary>The scripts the list shows: all of them, or only those that need review.</summary>
    public ObservableCollection<ScriptListItem> Scripts { get; } = [];

    [ObservableProperty]
    public partial ScriptListItem? SelectedScript { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial ScriptEditorViewModel? Editor { get; private set; }

    /// <summary>The review of the selected script, while it needs review; null otherwise.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    [NotifyPropertyChangedFor(nameof(HasDetail))]
    public partial ScriptReviewViewModel? Review { get; private set; }

    /// <summary>The right-hand side shows an editor, a review or the Python section.</summary>
    public bool HasDetail => Editor is not null || Review is not null || IsPythonOpen;

    /// <summary>How many saved scripts need review, whatever the filter shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsReviewText))]
    public partial int NeedsReviewCount { get; private set; }

    /// <summary>"2 scripts need review.", or null when none does.</summary>
    public string? NeedsReviewText => NeedsReviewCount switch
    {
        0 => null,
        1 => T.Get("Scripts.NeedsReviewOne"),
        var n => T.Format("Scripts.NeedsReviewCount", n.ToString(CultureInfo.CurrentCulture)),
    };

    /// <summary>When on, the list shows only the scripts that need review.</summary>
    [ObservableProperty]
    public partial bool ShowOnlyNeedsReview { get; set; }

    /// <summary>Errors of the list itself: loading or removing.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [RelayCommand]
    public async Task LoadAsync()
    {
        IReadOnlyList<SavedScript> list;
        try
        {
            list = await _library.ListAsync().ConfigureAwait(true);
            ErrorMessage = null;
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = T.Format("Scripts.LoadFailed", CoreText.ForUser(ex));
            list = [];
        }

        _all = list;
        NeedsReviewCount = list.Count(s => s.NeedsReview);
        if (NeedsReviewCount == 0 && ShowOnlyNeedsReview)
        {
            // Nothing left to review: show the whole list again (the change rebuilds it).
            ShowOnlyNeedsReview = false;
            return;
        }

        Rebuild();
    }

    partial void OnShowOnlyNeedsReviewChanged(bool value) => Rebuild();

    /// <summary>Fills the list from the last load and keeps the open script selected while it is shown.</summary>
    private void Rebuild()
    {
        var keep = Editor is { IsNew: false } editor ? editor.Id
            : Review is { } review ? review.Id
            : (Guid?)null;
        _suppressOpen = true;
        try
        {
            Scripts.Clear();
            foreach (var script in _all.Where(s => !ShowOnlyNeedsReview || s.NeedsReview))
            {
                Scripts.Add(new ScriptListItem(script));
            }

            SelectedScript = keep is { } id ? Scripts.FirstOrDefault(s => s.Id == id) : null;
        }
        finally
        {
            _suppressOpen = false;
        }
    }

    [RelayCommand]
    private void Add() => OpenNew(new ScriptEditorViewModel(null, _library, _confirm, python: _python));

    /// <summary>Opens a new script pre-filled from a draft (name empty, writes ask, Python runs ask).</summary>
    public void StartDraft(ScriptDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        OpenNew(new ScriptEditorViewModel(null, _library, _confirm, draft.Source, _python, draft.Language)
        {
            Notice = draft.Language == ScriptLanguage.Python ? PythonDraftNotice : DraftNotice,
        });
    }

    /// <summary>Shows the Python section on the right (no script selected).</summary>
    [RelayCommand]
    private void ShowPython()
    {
        ErrorMessage = null;
        _suppressOpen = true;
        try
        {
            SelectedScript = null;
        }
        finally
        {
            _suppressOpen = false;
        }

        SetDetail(null, null);
        IsPythonOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        Guid id;
        string name;
        if (Review is { } review)
        {
            (id, name) = (review.Id, review.Name);
        }
        else if (Editor is { IsNew: false } editor)
        {
            (id, name) = (editor.Id, SelectedScript?.Name ?? editor.Name);
        }
        else
        {
            return;
        }

        if (!_confirm.Confirm(
            T.Get("Scripts.RemoveTitle"),
            T.Format("Scripts.RemoveQuestion", name)))
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await _library.RemoveAsync(id).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
            return;
        }

        SetDetail(null, null);
        await LoadAsync().ConfigureAwait(true);
    }

    private bool CanRemove() => Editor is { IsNew: false } || Review is not null;

    partial void OnSelectedScriptChanged(ScriptListItem? value)
    {
        if (_suppressOpen)
        {
            return;
        }

        ErrorMessage = null;
        if (value is null)
        {
            SetDetail(null, null);
        }
        else if (value.Script.NeedsReview)
        {
            SetDetail(null, new ScriptReviewViewModel(value.Script, _library, _python));
        }
        else
        {
            SetDetail(new ScriptEditorViewModel(value.Script, _library, _confirm, python: _python), null);
        }
    }

    private void OpenNew(ScriptEditorViewModel editor)
    {
        ErrorMessage = null;
        _suppressOpen = true;
        try
        {
            SelectedScript = null;
        }
        finally
        {
            _suppressOpen = false;
        }

        SetDetail(editor, null);
    }

    /// <summary>Shows an editor, a review or nothing on the right (at most one of the two is set).</summary>
    private void SetDetail(ScriptEditorViewModel? editor, ScriptReviewViewModel? review)
    {
        IsPythonOpen = false;
        if (Editor is { } oldEditor)
        {
            oldEditor.Saved -= OnEditorSaved;
            oldEditor.PropertyChanged -= OnEditorPropertyChanged;
        }

        if (Review is { } oldReview)
        {
            oldReview.Approved -= OnReviewApproved;
            oldReview.EditRequested -= OnReviewEditRequested;
            oldReview.Closed -= OnReviewClosed;
        }

        Editor = editor;
        Review = review;
        if (editor is not null)
        {
            editor.Saved += OnEditorSaved;
            editor.PropertyChanged += OnEditorPropertyChanged;
        }

        if (review is not null)
        {
            review.Approved += OnReviewApproved;
            review.EditRequested += OnReviewEditRequested;
            review.Closed += OnReviewClosed;
        }
    }

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScriptEditorViewModel.IsNew))
        {
            RemoveCommand.NotifyCanExecuteChanged();
        }
    }

    // LoadAsync reports store errors itself.
    private async void OnEditorSaved(object? sender, SavedScript e) => await LoadAsync().ConfigureAwait(true);

    /// <summary>The approved script opens in the editor, which says that it is now enabled.</summary>
    private async void OnReviewApproved(object? sender, SavedScript approved)
    {
        SetDetail(new ScriptEditorViewModel(approved, _library, _confirm, python: _python) { Notice = T.Get("Scripts.ApprovedNotice") }, null);
        await LoadAsync().ConfigureAwait(true);
    }

    /// <summary>Editing instead of approving: saving from the editor counts as review.</summary>
    private void OnReviewEditRequested(object? sender, EventArgs e)
    {
        if (sender is ScriptReviewViewModel review)
        {
            SetDetail(new ScriptEditorViewModel(review.Script, _library, _confirm, python: _python), null);
        }
    }

    private void OnReviewClosed(object? sender, EventArgs e) => SelectedScript = null;
}
