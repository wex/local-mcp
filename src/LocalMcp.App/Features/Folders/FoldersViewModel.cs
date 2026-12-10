using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Folders;

/// <summary>A shared folder as the list shows it.</summary>
internal sealed record SharedFolderItem(SharedFolder Folder)
{
    public Guid Id => Folder.Id;

    public string Name => Folder.Name;

    public string Path => Folder.Path;

    public bool IsReadWrite => Folder.Access == FolderAccess.ReadWrite;

    public string AccessLabel => T.Get(IsReadWrite ? "Folders.AccessReadWrite" : "Folders.AccessReadOnly");
}

/// <summary>
/// The Shared folders page (WP 2B, SPEC 8.3): the list on the left, an editor on the right
/// for adding a folder or changing its name and access. The store validates; its messages are
/// shown next to the form.
/// </summary>
internal sealed partial class FoldersViewModel : ObservableObject
{
    private readonly ISharedFolders _folders;
    private readonly IFolderDialogs _dialogs;
    private Guid _editId;
    private bool _suppressOpen;

    public FoldersViewModel(ISharedFolders folders, IFolderDialogs dialogs)
    {
        _folders = folders;
        _dialogs = dialogs;
    }

    public ObservableCollection<SharedFolderItem> Folders { get; } = [];

    [ObservableProperty]
    public partial SharedFolderItem? SelectedFolder { get; set; }

    /// <summary>Load errors (for example an unreadable settings file).</summary>
    [ObservableProperty]
    public partial string? ListError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial bool IsEditing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial bool IsNew { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial string FolderPath { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyPropertyChangedFor(nameof(Heading))]
    [NotifyPropertyChangedFor(nameof(AgentPathPattern))]
    [NotifyPropertyChangedFor(nameof(AgentPathExample))]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReadOnlyAccess))]
    [NotifyPropertyChangedFor(nameof(IsReadWriteAccess))]
    public partial FolderAccess Access { get; set; } = FolderAccess.ReadOnly;

    /// <summary>Validation error from the last save, shown next to the form.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    public bool IsReadOnlyAccess
    {
        get => Access == FolderAccess.ReadOnly;
        set
        {
            if (value)
            {
                Access = FolderAccess.ReadOnly;
            }
        }
    }

    public bool IsReadWriteAccess
    {
        get => Access == FolderAccess.ReadWrite;
        set
        {
            if (value)
            {
                Access = FolderAccess.ReadWrite;
            }
        }
    }

    public string Heading => IsNew ? T.Get("Folders.HeadingNew") : T.Format("Folders.HeadingEdit", Name);

    /// <summary>How agents refer to a file in this folder.</summary>
    public string AgentPathPattern => DisplayName + "/" + T.Get("Folders.PathInsideFolder");

    public string AgentPathExample => $"{DisplayName}/orders.csv";

    private string DisplayName => string.IsNullOrWhiteSpace(Name) ? T.Get("Folders.NamePlaceholder") : Name.Trim();

    [RelayCommand]
    public async Task LoadAsync()
    {
        IReadOnlyList<SharedFolder> list;
        try
        {
            list = await _folders.ListAsync().ConfigureAwait(true);
            ListError = null;
        }
        catch (LocalMcpException ex)
        {
            ListError = CoreText.ForUser(ex);
            list = [];
        }

        _suppressOpen = true;
        try
        {
            Folders.Clear();
            foreach (var folder in list)
            {
                Folders.Add(new SharedFolderItem(folder));
            }

            SelectedFolder = IsEditing && !IsNew ? Folders.FirstOrDefault(f => f.Id == _editId) : null;
        }
        finally
        {
            _suppressOpen = false;
        }
    }

    [RelayCommand]
    private void Add()
    {
        _suppressOpen = true;
        try
        {
            SelectedFolder = null;
        }
        finally
        {
            _suppressOpen = false;
        }

        _editId = Guid.NewGuid();
        IsNew = true;
        IsEditing = true;
        FolderPath = string.Empty;
        Name = string.Empty;
        Access = FolderAccess.ReadOnly;
        ErrorMessage = null;
        InfoMessage = null;
    }

    [RelayCommand]
    private void Browse()
    {
        var picked = _dialogs.PickFolder(string.IsNullOrWhiteSpace(FolderPath) ? null : FolderPath);
        if (picked is null)
        {
            return;
        }

        FolderPath = picked;
        ErrorMessage = null;
        if (string.IsNullOrWhiteSpace(Name))
        {
            Name = SuggestName(picked);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        var folder = new SharedFolder
        {
            Id = _editId,
            Name = Name.Trim(),
            Path = FolderPath.Trim(),
            Access = Access,
        };

        try
        {
            await _folders.SaveAsync(folder).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
            return;
        }

        IsNew = false;
        Name = folder.Name;
        InfoMessage = T.Format(folder.Access == FolderAccess.ReadWrite ? "Folders.SavedReadWrite" : "Folders.SavedReadOnly", folder.Name);
        await LoadAsync().ConfigureAwait(true);

        // Show the stored (normalised) path.
        if (SelectedFolder is { } saved)
        {
            FolderPath = saved.Path;
        }
    }

    private bool CanSave() => IsEditing && !string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(FolderPath);

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        if (!IsEditing || IsNew)
        {
            return;
        }

        var name = SelectedFolder?.Name ?? Name;
        if (!_dialogs.Confirm(
            T.Get("Folders.StopSharingTitle"),
            T.Format("Folders.StopSharingQuestion", name)))
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await _folders.RemoveAsync(_editId).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
            return;
        }

        CloseEditor();
        await LoadAsync().ConfigureAwait(true);
    }

    private bool CanRemove() => IsEditing && !IsNew;

    [RelayCommand]
    private void Cancel()
    {
        if (IsNew || SelectedFolder is null)
        {
            CloseEditor();
            return;
        }

        Open(SelectedFolder);
    }

    partial void OnSelectedFolderChanged(SharedFolderItem? value)
    {
        if (_suppressOpen)
        {
            return;
        }

        if (value is null)
        {
            CloseEditor();
            return;
        }

        Open(value);
    }

    partial void OnIsEditingChanged(bool value) => SaveCommand.NotifyCanExecuteChanged();

    private void Open(SharedFolderItem item)
    {
        _editId = item.Id;
        IsNew = false;
        IsEditing = true;
        FolderPath = item.Path;
        Name = item.Name;
        Access = item.Folder.Access;
        ErrorMessage = null;
        InfoMessage = null;
    }

    private void CloseEditor()
    {
        IsEditing = false;
        IsNew = false;
        FolderPath = string.Empty;
        Name = string.Empty;
        Access = FolderAccess.ReadOnly;
        ErrorMessage = null;
        InfoMessage = null;
    }

    /// <summary>A valid shared folder name made from the folder's own name, e.g. "Sales Reports" -> "Sales-Reports".</summary>
    internal static string SuggestName(string folderPath)
    {
        var leaf = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folderPath));
        var builder = new StringBuilder();
        foreach (var c in leaf)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var name = builder.ToString().Trim('-', '.');
        if (name.Length > 64)
        {
            name = name[..64].TrimEnd('-', '.');
        }

        return name.Any(char.IsAsciiLetterOrDigit) ? name : "folder";
    }
}
