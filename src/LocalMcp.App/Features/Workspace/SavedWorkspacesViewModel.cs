using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace;

namespace LocalMcp.App.Features.Workspace;

/// <summary>A saved workspace as the list shows it.</summary>
internal sealed record SavedWorkspaceItem(SavedWorkspaceInfo Info)
{
    public string Name => Info.Name;

    public string SizeText => WorkspaceSettingsRules.FormatBytes(Info.SizeBytes);

    public string ModifiedText => Info.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    /// <summary>"3 tables: a, b, c", the first few names only, or the problem with the file.</summary>
    public string TablesText
    {
        get
        {
            if (Info.Problem is { } problem)
            {
                return problem;
            }

            var count = Info.Tables.Count;
            var names = string.Join(", ", Info.Tables.Take(5)) + (count > 5 ? ", ..." : string.Empty);
            return count switch
            {
                0 => "No tables",
                1 => "1 table: " + names,
                _ => $"{count.ToString(CultureInfo.CurrentCulture)} tables: {names}",
            };
        }
    }

    public bool HasProblem => Info.Problem is not null;
}

/// <summary>
/// The saved workspaces section of the Workspace page (WP 4C): what agents saved with
/// <c>workspace_save</c>, with size and date. Only the user deletes and renames them; agents
/// can list, save and open but not remove.
/// </summary>
internal sealed partial class SavedWorkspacesViewModel : ObservableObject
{
    public const string Explanation =
        "Agents keep a session's tables with workspace_save and open them again in a later session with workspace_open. Saved workspaces stay until you delete them here; agents cannot delete or rename them.";

    private readonly ISavedWorkspaces _store;
    private readonly IConfirmationPrompt _confirm;

    public SavedWorkspacesViewModel(ISavedWorkspaces store, IConfirmationPrompt confirm)
    {
        _store = store;
        _confirm = confirm;
    }

    public ObservableCollection<SavedWorkspaceItem> Items { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameCommand))]
    public partial SavedWorkspaceItem? Selected { get; set; }

    /// <summary>The new name typed for <see cref="Selected"/>.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameCommand))]
    public partial string NewName { get; set; } = string.Empty;

    /// <summary>"1.2 GiB in 3 saved workspaces".</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = "Loading...";

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    public string Folder => _store.Directory;

    [RelayCommand]
    public async Task LoadAsync()
    {
        IReadOnlyList<SavedWorkspaceInfo> list;
        try
        {
            list = await _store.ListAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is LocalMcpException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = $"The saved workspaces could not be read: {ex.Message}";
            Summary = "Unknown";
            return;
        }

        var keep = Selected?.Name;
        Items.Clear();
        foreach (var info in list)
        {
            Items.Add(new SavedWorkspaceItem(info));
        }

        Selected = keep is null ? null : Items.FirstOrDefault(i => string.Equals(i.Name, keep, StringComparison.OrdinalIgnoreCase));
        var bytes = list.Sum(i => i.SizeBytes);
        Summary = list.Count switch
        {
            0 => "No saved workspaces.",
            1 => $"{WorkspaceSettingsRules.FormatBytes(bytes)} in 1 saved workspace.",
            _ => $"{WorkspaceSettingsRules.FormatBytes(bytes)} in {list.Count.ToString(CultureInfo.CurrentCulture)} saved workspaces.",
        };
    }

    partial void OnSelectedChanged(SavedWorkspaceItem? value) => NewName = value?.Name ?? string.Empty;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (Selected is not { } item)
        {
            return;
        }

        if (!_confirm.Confirm(
            "Delete saved workspace",
            $"Delete the saved workspace '{item.Name}' ({item.SizeText})? Agents can no longer open it. This cannot be undone."))
        {
            return;
        }

        ErrorMessage = null;
        InfoMessage = null;
        try
        {
            await _store.DeleteAsync(item.Name).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        Selected = null;
        InfoMessage = $"Deleted '{item.Name}'.";
        await LoadAsync().ConfigureAwait(true);
    }

    private bool CanDelete() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanRename))]
    private async Task RenameAsync()
    {
        if (Selected is not { } item)
        {
            return;
        }

        var newName = NewName.Trim();
        ErrorMessage = null;
        InfoMessage = null;
        if (!SavedWorkspaceNames.IsValid(newName))
        {
            ErrorMessage = $"'{newName}' is not a valid name. {SavedWorkspaceNames.Rule}";
            return;
        }

        try
        {
            await _store.RenameAsync(item.Name, newName).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        InfoMessage = $"Renamed '{item.Name}' to '{newName}'.";
        Selected = null;
        await LoadAsync().ConfigureAwait(true);
        Selected = Items.FirstOrDefault(i => string.Equals(i.Name, newName, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanRename() =>
        Selected is { } item && !string.IsNullOrWhiteSpace(NewName) && !string.Equals(NewName.Trim(), item.Name, StringComparison.Ordinal);
}
