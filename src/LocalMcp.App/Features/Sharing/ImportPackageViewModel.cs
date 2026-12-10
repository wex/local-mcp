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
/// Import on the Sharing page (WP 6B): open a package, see what is in it and what clashes with
/// names here, tick what to import and choose new names.
/// </summary>
internal sealed partial class ImportPackageViewModel : ObservableObject
{
    private const int MaxNameLength = 64;

    private readonly IProjectPackageService _packages;
    private readonly ISavedWorkspaces _saved;
    private readonly IScriptLibrary _scripts;
    private readonly IProfileStore _profiles;
    private readonly ISharingDialogs _dialogs;
    private readonly Dictionary<ImportKind, HashSet<string>> _existing = [];

    public ImportPackageViewModel(IProjectPackageService packages, ISavedWorkspaces saved, IScriptLibrary scripts, IProfileStore profiles, ISharingDialogs dialogs)
    {
        _packages = packages;
        _saved = saved;
        _scripts = scripts;
        _profiles = profiles;
        _dialogs = dialogs;
    }

    /// <summary>Raised after an import created something (the export lists change).</summary>
    public event EventHandler? Imported;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    public partial PackagePreview? Preview { get; private set; }

    public bool HasPreview => Preview is not null;

    /// <summary>"sales.lmcp, made by Niko on 10.12.2026 with local-mcp 1.4.0 (1.2 MiB)".</summary>
    [ObservableProperty]
    public partial string? PackageSummary { get; private set; }

    [ObservableProperty]
    public partial string? PackageNote { get; private set; }

    /// <summary>The package's tables as one saved workspace, or null when it has none.</summary>
    [ObservableProperty]
    public partial ImportRow? Workspace { get; private set; }

    public ObservableCollection<PackageTableRow> Tables { get; } = [];

    public ObservableCollection<ImportRow> Scripts { get; } = [];

    public ObservableCollection<ImportRow> Profiles { get; } = [];

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    public partial bool IsBusy { get; private set; }

    private IEnumerable<ImportRow> Rows => (Workspace is null ? [] : new[] { Workspace }).Concat(Scripts).Concat(Profiles);

    private bool CanOpen() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenAsync()
    {
        var path = _dialogs.PickOpenFile();
        if (path is null)
        {
            return;
        }

        ErrorMessage = null;
        InfoMessage = null;
        Cancel();
        IsBusy = true;
        try
        {
            var preview = await _packages.OpenAsync(path).ConfigureAwait(true);
            _existing[ImportKind.Workspace] = (await _saved.ListAsync().ConfigureAwait(true)).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _existing[ImportKind.Script] = (await _scripts.ListAsync().ConfigureAwait(true)).Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _existing[ImportKind.Profile] = (await _profiles.ListAsync().ConfigureAwait(true)).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Show(preview);
        }
        catch (Exception ex) when (ex is LocalMcpException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = CoreText.ForUser(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanImport() => !IsBusy && Preview is not null && Rows.Any(r => r.IsSelected) && Rows.All(r => !r.IsSelected || r.Problem is null);

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportAsync()
    {
        if (Preview is not { } preview)
        {
            return;
        }

        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var result = await _packages.ImportAsync(
                preview.Id,
                new PackageImportRequest
                {
                    WorkspaceName = Workspace is { IsSelected: true } workspace ? workspace.NewName.Trim() : null,
                    Scripts = Scripts.Where(s => s.IsSelected).ToDictionary(s => s.Name, s => s.NewName.Trim()),
                    Profiles = Profiles.Where(p => p.IsSelected).ToDictionary(p => p.Name, p => p.NewName.Trim()),
                }).ConfigureAwait(true);
            Cancel();
            InfoMessage = T.Format(
                "Sharing.Imported",
                result.WorkspaceName ?? T.Get("Sharing.NoWorkspaceImported"),
                result.Scripts.Count.ToString(CultureInfo.CurrentCulture),
                result.Profiles.Count.ToString(CultureInfo.CurrentCulture));

            // Every imported script needs review before agents can use it (PLAN 7e).
            if (ReviewText(result.Scripts.Count) is { } review)
            {
                InfoMessage += " " + review;
            }

            Imported?.Invoke(this, EventArgs.Empty);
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

    /// <summary>"2 imported scripts wait for review on the Scripts page.", or null for none.</summary>
    private static string? ReviewText(int scripts) => scripts switch
    {
        0 => null,
        1 => T.Get("Sharing.ImportedScriptNeedsReview"),
        _ => T.Format("Sharing.ImportedScriptsNeedReview", scripts.ToString(CultureInfo.CurrentCulture)),
    };

    private bool CanCancel() => Preview is not null;

    /// <summary>Forgets the opened package and what was unpacked from it.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (Preview is { } preview)
        {
            _packages.Close(preview.Id);
        }

        foreach (var row in Rows)
        {
            row.PropertyChanged -= OnRowChanged;
        }

        Preview = null;
        PackageSummary = null;
        PackageNote = null;
        Workspace = null;
        Tables.Clear();
        Scripts.Clear();
        Profiles.Clear();
    }

    private void Show(PackagePreview preview)
    {
        Preview = preview;
        var by = preview.CreatedBy.Length > 0 ? preview.CreatedBy : T.Get("Sharing.UnknownCreator");
        PackageSummary = T.Format(
            "Sharing.PackageSummary",
            preview.FileName,
            by,
            preview.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            preview.AppVersion,
            LocalMcp.App.Features.Workspace.ByteSize.Format(preview.Bytes));
        PackageNote = preview.Note.Length > 0 ? preview.Note : null;

        if (preview.WorkspaceName is { } workspaceName)
        {
            var tables = preview.Tables.Count == 1
                ? T.Get("Sharing.OneTable")
                : T.Format("Sharing.Tables", preview.Tables.Count.ToString(CultureInfo.CurrentCulture));
            Workspace = Watch(new ImportRow(ImportKind.Workspace, workspaceName, tables, preview.WorkspaceNameTaken, Suggest(ImportKind.Workspace, workspaceName)));
        }

        foreach (var table in preview.Tables)
        {
            var sources = table.SourceProfiles.Count == 0
                ? T.Get("Sharing.SourcesUnknown")
                : T.Format(table.UnknownOrigin ? "Sharing.SourcesPartlyKnown" : "Sharing.Sources", string.Join(", ", table.SourceProfiles));
            Tables.Add(new PackageTableRow(table.Name, SharingTexts.Rows(table.RowCount), sources));
        }

        foreach (var script in preview.Scripts)
        {
            Scripts.Add(Watch(new ImportRow(ImportKind.Script, script.Script.Name, script.Script.Description, script.NameTaken, Suggest(ImportKind.Script, script.Script.Name))));
        }

        foreach (var profile in preview.Profiles)
        {
            Profiles.Add(Watch(new ImportRow(ImportKind.Profile, profile.Profile.Name, SharingTexts.Template(profile.Profile), profile.NameTaken, Suggest(ImportKind.Profile, profile.Profile.Name))));
        }

        Validate();
    }

    private ImportRow Watch(ImportRow row)
    {
        row.PropertyChanged += OnRowChanged;
        return row;
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ImportRow.NewName) or nameof(ImportRow.IsSelected))
        {
            Validate();
        }
    }

    /// <summary>Sets each ticked row's problem: an invalid name, one in use here, or one used twice.</summary>
    private void Validate()
    {
        foreach (var group in Rows.GroupBy(r => r.Kind))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in group)
            {
                var name = row.NewName.Trim();
                row.Problem = !row.IsSelected ? null
                    : !IsValidName(row.Kind, name) ? T.Get(row.Kind == ImportKind.Workspace ? "Sharing.InvalidWorkspaceName" : "Sharing.InvalidName")
                    : Taken(row.Kind, name) ? T.Get("Sharing.NameInUse")
                    : !seen.Add(name) ? T.Get("Sharing.NameTwice")
                    : null;
            }
        }

        ImportCommand.NotifyCanExecuteChanged();
    }

    private bool Taken(ImportKind kind, string name) => _existing.TryGetValue(kind, out var names) && names.Contains(name);

    /// <summary>The package's name, or the first free <c>name_2</c>, <c>name_3</c>, ... when it is taken here.</summary>
    private string Suggest(ImportKind kind, string name)
    {
        if (!Taken(kind, name))
        {
            return name;
        }

        for (var i = 2; ; i++)
        {
            var suffix = "_" + i.ToString(CultureInfo.InvariantCulture);
            var candidate = (name.Length + suffix.Length > MaxNameLength ? name[..(MaxNameLength - suffix.Length)] : name) + suffix;
            if (!Taken(kind, candidate) && !Rows.Any(r => r.Kind == kind && string.Equals(r.NewName, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
        }
    }

    /// <summary>The app's name rules: saved workspaces by their own rule, scripts and profiles 1-64 of [A-Za-z0-9._-].</summary>
    private static bool IsValidName(ImportKind kind, string name) => kind == ImportKind.Workspace
        ? SavedWorkspaceNames.IsValid(name)
        : name.Length is > 0 and <= MaxNameLength && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && name.Any(char.IsAsciiLetterOrDigit);
}
