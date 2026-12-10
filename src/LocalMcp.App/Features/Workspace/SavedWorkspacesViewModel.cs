using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Workspace;

namespace LocalMcp.App.Features.Workspace;

/// <summary>A saved workspace as the list shows it.</summary>
internal sealed record SavedWorkspaceItem(SavedWorkspaceInfo Info)
{
    public string Name => Info.Name;

    public string SizeText => ByteSize.Format(Info.SizeBytes);

    public string ModifiedText => Info.Modified.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    /// <summary>"3 tables: a, b, c", the first few names only, or the problem with the file.</summary>
    public string TablesText
    {
        get
        {
            if (Info.Problem is { } problem)
            {
                return CoreText.ForUser(problem);
            }

            var count = Info.Tables.Count;
            var names = string.Join(", ", Info.Tables.Take(5)) + (count > 5 ? ", ..." : string.Empty);
            return count switch
            {
                0 => T.Get("Workspace.NoTables"),
                1 => T.Format("Workspace.OneTable", names),
                _ => T.Format("Workspace.ManyTables", count, names),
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
    public partial string Summary { get; private set; } = T.Get("Workspace.Loading");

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
            ErrorMessage = T.Format("Workspace.SavedUnreadable", CoreText.ForUser(ex));
            Summary = T.Get("Workspace.Unknown");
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
            0 => T.Get("Workspace.NoSaved"),
            1 => T.Format("Workspace.OneSaved", ByteSize.Format(bytes)),
            _ => T.Format("Workspace.ManySaved", ByteSize.Format(bytes), list.Count),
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
            T.Get("Workspace.DeleteTitle"),
            T.Format("Workspace.DeleteQuestion", item.Name, item.SizeText)))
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
            ErrorMessage = CoreText.ForUser(ex);
            return;
        }

        Selected = null;
        InfoMessage = T.Format("Workspace.Deleted", item.Name);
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
            ErrorMessage = T.Format("Workspace.InvalidName", newName, SavedWorkspaceNames.MaxLength);
            return;
        }

        try
        {
            await _store.RenameAsync(item.Name, newName).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
            return;
        }

        InfoMessage = T.Format("Workspace.Renamed", item.Name, newName);
        Selected = null;
        await LoadAsync().ConfigureAwait(true);
        Selected = Items.FirstOrDefault(i => string.Equals(i.Name, newName, StringComparison.OrdinalIgnoreCase));
    }

    private bool CanRename() =>
        Selected is { } item && !string.IsNullOrWhiteSpace(NewName) && !string.Equals(NewName.Trim(), item.Name, StringComparison.Ordinal);
}
