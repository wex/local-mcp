using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;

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

    public string UpdatedText => Script.Updated == default
        ? string.Empty
        : "Updated " + Script.Updated.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
}

/// <summary>
/// The Scripts page (SPEC 9.5): saved scripts on the left, an editor on the right. Agents can
/// list and run these scripts but never change them; this page is the only place that does.
/// </summary>
internal sealed partial class ScriptsViewModel : ObservableObject
{
    internal const string DraftNotice =
        "Pre-filled from a run_js call in the activity log. Review the source, give the script a name and describe it and its parameters for agents.";

    private readonly IScriptLibrary _library;
    private readonly IConfirmationPrompt _confirm;
    private bool _suppressOpen;

    public ScriptsViewModel(IScriptLibrary library, IConfirmationPrompt confirm)
    {
        _library = library;
        _confirm = confirm;
    }

    public ObservableCollection<ScriptListItem> Scripts { get; } = [];

    [ObservableProperty]
    public partial ScriptListItem? SelectedScript { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial ScriptEditorViewModel? Editor { get; private set; }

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
            ErrorMessage = $"The saved scripts could not be read: {ex.Message}";
            list = [];
        }

        var keep = Editor is { IsNew: false } editor ? editor.Id : (Guid?)null;
        _suppressOpen = true;
        try
        {
            Scripts.Clear();
            foreach (var script in list)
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
    private void Add() => OpenNew(new ScriptEditorViewModel(null, _library, _confirm));

    /// <summary>Opens a new script pre-filled from a draft (name empty, writes ask).</summary>
    public void StartDraft(ScriptDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        OpenNew(new ScriptEditorViewModel(null, _library, _confirm, draft.Source)
        {
            Notice = DraftNotice,
        });
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        var editor = Editor;
        if (editor is null || editor.IsNew)
        {
            return;
        }

        var name = SelectedScript?.Name ?? editor.Name;
        if (!_confirm.Confirm(
            "Remove script",
            $"Remove the script '{name}'? Agents will no longer be able to run it. This cannot be undone."))
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await _library.RemoveAsync(editor.Id).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = $"{ex.Code.ToWire()}: {ex.Message}";
            return;
        }

        SetEditor(null);
        await LoadAsync().ConfigureAwait(true);
    }

    private bool CanRemove() => Editor is { IsNew: false };

    partial void OnSelectedScriptChanged(ScriptListItem? value)
    {
        if (_suppressOpen)
        {
            return;
        }

        ErrorMessage = null;
        SetEditor(value is null ? null : new ScriptEditorViewModel(value.Script, _library, _confirm));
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

        SetEditor(editor);
    }

    private void SetEditor(ScriptEditorViewModel? editor)
    {
        if (Editor is { } old)
        {
            old.Saved -= OnEditorSaved;
            old.PropertyChanged -= OnEditorPropertyChanged;
        }

        Editor = editor;
        if (editor is not null)
        {
            editor.Saved += OnEditorSaved;
            editor.PropertyChanged += OnEditorPropertyChanged;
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
}
