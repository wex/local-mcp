using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Features.Profiles;

/// <summary>The Profiles page: list on the left, editor on the right (SPEC 8.1).</summary>
internal sealed partial class ProfilesViewModel : ObservableObject
{
    private readonly IProfileStore _profiles;
    private readonly ISecretStore _secrets;
    private readonly IQueryRunner _runner;
    private readonly IConnectionInputSplitter _splitter;
    private readonly IConfirmationPrompt _confirm;
    private readonly IApiSourceStore? _apis;
    private readonly AppPaths? _paths;
    private readonly IDatabaseFilePicker? _picker;
    private bool _suppressOpen;

    public ProfilesViewModel(
        IProfileStore profiles,
        ISecretStore secrets,
        IQueryRunner runner,
        IConnectionInputSplitter splitter,
        IConfirmationPrompt confirm,
        IApiSourceStore? apis = null,
        AppPaths? paths = null,
        IDatabaseFilePicker? picker = null)
    {
        _profiles = profiles;
        _secrets = secrets;
        _runner = runner;
        _splitter = splitter;
        _confirm = confirm;
        _apis = apis;
        _paths = paths;
        _picker = picker;
    }

    public ObservableCollection<Profile> Profiles { get; } = [];

    [ObservableProperty]
    public partial Profile? SelectedProfile { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial ProfileEditorViewModel? Editor { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>The editor being opened for the last selection; tests await it.</summary>
    internal Task EditorLoading { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    public async Task LoadAsync()
    {
        var list = await _profiles.ListAsync().ConfigureAwait(true);
        var keep = Editor?.Id;

        _suppressOpen = true;
        try
        {
            Profiles.Clear();
            foreach (var p in list)
            {
                Profiles.Add(p);
            }

            SelectedProfile = keep is { } id ? Profiles.FirstOrDefault(p => p.Id == id) : null;
        }
        finally
        {
            _suppressOpen = false;
        }
    }

    [RelayCommand]
    private void Add()
    {
        ErrorMessage = null;
        _suppressOpen = true;
        try
        {
            SelectedProfile = null;
        }
        finally
        {
            _suppressOpen = false;
        }

        SetEditor(CreateEditor(null, hasStoredSecret: false));
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        var editor = Editor;
        if (editor is null || editor.IsNew)
        {
            return;
        }

        if (!_confirm.Confirm(
            T.Get("Profiles.RemoveTitle"),
            T.Format("Profiles.RemoveQuestion", editor.Name)))
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await _profiles.RemoveAsync(editor.Id).ConfigureAwait(true);
            await _secrets.RemoveAsync(editor.Id).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
            return;
        }

        SetEditor(null);
        await LoadAsync().ConfigureAwait(true);
    }

    private bool CanRemove() => Editor is { IsNew: false };

    partial void OnSelectedProfileChanged(Profile? value)
    {
        if (_suppressOpen)
        {
            return;
        }

        ErrorMessage = null;
        EditorLoading = value is null ? Task.CompletedTask : OpenAsync(value);
    }

    private async Task OpenAsync(Profile profile)
    {
        var hasSecret = await HasSecretAsync(profile.Id, SecretKind.Password).ConfigureAwait(true);
        var hasClientKeyPassword = await HasSecretAsync(profile.Id, SecretKind.ClientKeyPassword).ConfigureAwait(true);

        // The user may have picked another profile meanwhile.
        if (ReferenceEquals(SelectedProfile, profile))
        {
            SetEditor(CreateEditor(profile, hasSecret, hasClientKeyPassword));
        }
    }

    /// <summary>Whether a secret is stored; one that cannot be read counts as none, with a message.</summary>
    private async Task<bool> HasSecretAsync(Guid profileId, SecretKind kind)
    {
        try
        {
            return await _secrets.GetAsync(profileId, kind).ConfigureAwait(true) is not null;
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = T.Format(
                kind == SecretKind.ClientKeyPassword ? "Profiles.StoredClientKeyPasswordUnreadable" : "Profiles.StoredPasswordUnreadable",
                CoreText.ForUser(ex));
            return false;
        }
    }

    private ProfileEditorViewModel CreateEditor(Profile? profile, bool hasStoredSecret, bool hasStoredClientKeyPassword = false) =>
        new(profile, hasStoredSecret, hasStoredClientKeyPassword, _profiles, _secrets, _runner, _splitter, _apis, _paths, _picker);

    private void SetEditor(ProfileEditorViewModel? editor)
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
        if (e.PropertyName == nameof(ProfileEditorViewModel.IsNew))
        {
            RemoveCommand.NotifyCanExecuteChanged();
        }
    }

    private async void OnEditorSaved(object? sender, Profile e)
    {
        try
        {
            await LoadAsync().ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ErrorMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
        }
    }
}
