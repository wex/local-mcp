using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Features.Folders;

/// <summary>A shared folder as the list shows it.</summary>
internal sealed record SharedFolderItem(SharedFolder Folder)
{
    public Guid Id => Folder.Id;

    public string Name => Folder.Name;

    /// <summary>The path as it is stored: a full path, or <c>files\...</c> inside a portable project.</summary>
    public string Path => Folder.Path;

    /// <summary>Stored relative to the project folder, so it moves with a portable project.</summary>
    public bool TravelsWithProject => ProjectPaths.IsProjectRelative(Folder.Path);

    public bool IsReadWrite => Folder.Access == FolderAccess.ReadWrite;

    public string AccessLabel => T.Get(IsReadWrite ? "Folders.AccessReadWrite" : "Folders.AccessReadOnly");
}

/// <summary>
/// The Shared folders page (WP 2B, SPEC 8.3): the list on the left, an editor on the right
/// for adding a folder or changing its name and access. The store validates; its messages are
/// shown next to the form.
/// </summary>
/// <remarks>
/// In a portable copy (PLAN 7j) the project's own files folder, <c>project\files</c>, can be
/// shared in one click, and a folder picked or typed inside it is stored as a path relative
/// to the project folder (<c>files\data</c>), which is also how the page shows it. Such a
/// folder keeps working when the whole project folder moves; any other folder is stored by
/// its full path and belongs to this computer.
/// </remarks>
internal sealed partial class FoldersViewModel : ObservableObject
{
    private readonly ISharedFolders _folders;
    private readonly IFolderDialogs _dialogs;
    private readonly AppPaths? _paths;
    private Guid _editId;
    private bool _suppressOpen;

    /// <param name="paths">This copy's paths; without them the page behaves as in an installed copy.</param>
    public FoldersViewModel(ISharedFolders folders, IFolderDialogs dialogs, AppPaths? paths = null)
    {
        _folders = folders;
        _dialogs = dialogs;
        _paths = paths is { IsPortable: true } ? paths : null;
    }

    /// <summary>Whether this is a portable copy, which has a files folder of its own to share.</summary>
    public bool IsPortable => _paths is not null;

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
    [NotifyPropertyChangedFor(nameof(TravelNote))]
    [NotifyPropertyChangedFor(nameof(StaysNote))]
    public partial string FolderPath { get; set; } = string.Empty;

    /// <summary>Says that the folder travels with the project; null unless the path is one inside the project's files folder.</summary>
    public string? TravelNote =>
        _paths is not null && ProjectPaths.TryResolve(_paths, FolderPath.Trim(), out _) ? T.Get("Folders.TravelsWithProject") : null;

    /// <summary>Says that the folder stays on this computer; null unless this is a portable copy and the path is a full one outside its files folder.</summary>
    public string? StaysNote =>
        _paths is not null && System.IO.Path.IsPathFullyQualified(FolderPath.Trim()) && !ProjectPaths.TryMakeRelative(_paths, FolderPath.Trim(), out _)
            ? T.Get("Folders.StaysOnThisComputer")
            : null;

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

    /// <summary>
    /// Shares the project's files folder read-only under the name "files" (or the next free
    /// one), creating the folder if the project does not have it yet, and opens it so the name
    /// and the access can be changed. When it is already shared, opens that folder instead.
    /// </summary>
    [RelayCommand]
    private async Task ShareProjectFilesAsync()
    {
        if (_paths is null)
        {
            return;
        }

        if (Folders.FirstOrDefault(f => IsProjectFilesFolder(f.Path)) is { } existing)
        {
            SelectedFolder = existing;
            return;
        }

        // The form shows what is being shared, and a refusal next to it.
        Add();
        FolderPath = PortableLayout.FilesFolder;
        Name = FreeName(PortableLayout.FilesFolder);
        await SaveAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void Browse()
    {
        var picked = _dialogs.PickFolder(InitialFolder());
        if (picked is null)
        {
            return;
        }

        // Inside the project's files folder: the path in the project, which is what is stored.
        FolderPath = _paths is not null && ProjectPaths.TryMakeRelative(_paths, picked, out var relative) ? relative : picked;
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
        var path = FolderPath.Trim();
        if (_paths is not null && ProjectPaths.TryMakeRelative(_paths, path, out var relative))
        {
            // A full path typed into the project's files folder would stop working when the
            // project moves, and the store refuses it; the path in the project means the same.
            path = relative;
        }

        var folder = new SharedFolder
        {
            Id = _editId,
            Name = Name.Trim(),
            Path = path,
            Access = Access,
        };

        if (IsProjectFilesFolder(path))
        {
            // A new project has no files folder until it is first shared.
            try
            {
                Directory.CreateDirectory(_paths!.ProjectFilesDirectory!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorMessage = T.Format("Folders.ProjectFilesNotCreated", ex.Message);
                return;
            }
        }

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
        else
        {
            FolderPath = path;
        }
    }

    /// <summary>Whether <paramref name="path"/> names the files folder of this portable project itself.</summary>
    private bool IsProjectFilesFolder(string path) =>
        _paths is not null
        && ProjectPaths.TryResolve(_paths, path, out var full)
        && string.Equals(full, _paths.ProjectFilesDirectory, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the folder picker opens: the folder in the form, or in a portable copy the project's files folder.</summary>
    private string? InitialFolder()
    {
        var current = FolderPath.Trim();
        if (_paths is null)
        {
            return current.Length == 0 ? null : current;
        }

        if (ProjectPaths.TryResolve(_paths, current, out var full))
        {
            return full;
        }

        return current.Length == 0 ? _paths.ProjectFilesDirectory : current;
    }

    /// <summary><paramref name="name"/>, or with the first number that makes it free: files, files-2, files-3.</summary>
    private string FreeName(string name)
    {
        var candidate = name;
        for (var n = 2; Folders.Any(f => string.Equals(f.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++)
        {
            candidate = $"{name}-{n}";
        }

        return candidate;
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
