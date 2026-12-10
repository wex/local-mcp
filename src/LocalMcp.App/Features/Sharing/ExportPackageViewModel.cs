using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Workspace;

namespace LocalMcp.App.Features.Sharing;

/// <summary>
/// Export on the Sharing page (WP 6B): pick a saved workspace, saved scripts and profiles, read
/// what leaves the computer, and save a package where the user chooses.
/// </summary>
internal sealed partial class ExportPackageViewModel : ObservableObject
{
    private readonly IProjectPackageService _packages;
    private readonly ISavedWorkspaces _saved;
    private readonly IScriptLibrary _scripts;
    private readonly IProfileStore _profiles;
    private readonly ISharingDialogs _dialogs;
    private readonly WorkspaceChoice _none = new(null, T.Get("Sharing.NoWorkspace"));

    public ExportPackageViewModel(IProjectPackageService packages, ISavedWorkspaces saved, IScriptLibrary scripts, IProfileStore profiles, ISharingDialogs dialogs)
    {
        _packages = packages;
        _saved = saved;
        _scripts = scripts;
        _profiles = profiles;
        _dialogs = dialogs;
        Workspaces.Add(_none);
        SelectedWorkspace = _none;
    }

    public ObservableCollection<WorkspaceChoice> Workspaces { get; } = [];

    public ObservableCollection<PackageItem> Scripts { get; } = [];

    public ObservableCollection<PackageItem> Profiles { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    [NotifyPropertyChangedFor(nameof(WorkspaceNotice))]
    public partial WorkspaceChoice? SelectedWorkspace { get; set; }

    [ObservableProperty]
    public partial bool IncludeUsernames { get; set; }

    [ObservableProperty]
    public partial string CreatedBy { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Note { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>What the chosen saved workspace puts in the file, or null when none is chosen.</summary>
    public string? WorkspaceNotice => SelectedWorkspace?.Name is { } name ? T.Format("Sharing.WorkspaceNotice", name) : null;

    [RelayCommand]
    public async Task LoadAsync()
    {
        ErrorMessage = null;
        try
        {
            var saved = await _saved.ListAsync().ConfigureAwait(true);
            var scripts = await _scripts.ListAsync().ConfigureAwait(true);
            var profiles = await _profiles.ListAsync().ConfigureAwait(true);

            var keep = SelectedWorkspace?.Name;
            Workspaces.Clear();
            Workspaces.Add(_none);
            foreach (var workspace in saved.Where(s => s.Problem is null))
            {
                Workspaces.Add(new WorkspaceChoice(workspace.Name, WorkspaceLabel(workspace)));
            }

            SelectedWorkspace = Workspaces.FirstOrDefault(w => w.Name is not null && string.Equals(w.Name, keep, StringComparison.OrdinalIgnoreCase)) ?? _none;
            Fill(Scripts, scripts.Select(s => new PackageItem(s.Name, s.Description)));
            Fill(Profiles, profiles.Select(p => new PackageItem(p.Name, SharingTexts.Kind(p.Kind) + (p.Description.Length > 0 ? " - " + p.Description : string.Empty))));
        }
        catch (Exception ex) when (ex is LocalMcpException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = T.Format("Sharing.LoadFailed", CoreText.ForUser(ex));
        }

        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool CanExport() =>
        !IsBusy && (SelectedWorkspace?.Name is not null || Scripts.Any(s => s.IsSelected) || Profiles.Any(p => p.IsSelected));

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        var suggested = (SelectedWorkspace?.Name ?? T.Get("Sharing.DefaultFileName")) + ProjectPackageFormat.FileExtension;
        var path = _dialogs.PickSaveFile(suggested);
        if (path is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _packages.ExportAsync(
                new PackageExportRequest
                {
                    SavedWorkspace = SelectedWorkspace?.Name,
                    Scripts = Scripts.Where(s => s.IsSelected).Select(s => s.Name).ToList(),
                    Profiles = Profiles.Where(p => p.IsSelected).Select(p => p.Name).ToList(),
                    IncludeUsernames = IncludeUsernames,
                    CreatedBy = CreatedBy.Trim(),
                    Note = Note.Trim(),
                },
                path).ConfigureAwait(true);
            InfoMessage = T.Format(
                "Sharing.Exported",
                Path.GetFileName(result.Path),
                LocalMcp.App.Features.Workspace.ByteSize.Format(result.Bytes),
                result.Tables.ToString(CultureInfo.CurrentCulture),
                result.Scripts.ToString(CultureInfo.CurrentCulture),
                result.Profiles.ToString(CultureInfo.CurrentCulture));
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = CoreText.ForUser(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string WorkspaceLabel(SavedWorkspaceInfo workspace)
    {
        var tables = workspace.Tables.Count == 1
            ? T.Get("Sharing.OneTable")
            : T.Format("Sharing.Tables", workspace.Tables.Count.ToString(CultureInfo.CurrentCulture));
        return $"{workspace.Name} ({tables}, {LocalMcp.App.Features.Workspace.ByteSize.Format(workspace.SizeBytes)})";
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
            ExportCommand.NotifyCanExecuteChanged();
        }
    }
}
