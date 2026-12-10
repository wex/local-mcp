using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Apis;

/// <summary>
/// The APIs page (PLAN 7g): the API sources on the left, the editor on the right, like the
/// Profiles page. When <c>api-sources.json</c> cannot be used, the store throws
/// <see cref="ErrorCode.Internal"/>; the page then shows the problem and nothing can be
/// changed until the file is fixed (the store never overwrites it).
/// </summary>
internal sealed partial class ApisViewModel : ObservableObject
{
    private readonly IApiSourceStore _sources;
    private readonly ISecretStore _secrets;
    private readonly IApiClient _client;
    private readonly IConfirmationPrompt _confirm;
    private bool _suppressOpen;

    public ApisViewModel(IApiSourceStore sources, ISecretStore secrets, IApiClient client, IConfirmationPrompt confirm)
    {
        _sources = sources;
        _secrets = secrets;
        _client = client;
        _confirm = confirm;
    }

    public ObservableCollection<ApiSource> Sources { get; } = [];

    [ObservableProperty]
    public partial ApiSource? SelectedSource { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial ApiSourceEditorViewModel? Editor { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>Why the API sources file cannot be used, or null. While set, nothing can be changed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial string? FileProblem { get; private set; }

    /// <summary>False while <see cref="FileProblem"/> is set.</summary>
    public bool IsEditable => FileProblem is null;

    /// <summary>The editor being opened for the last selection; tests await it.</summary>
    internal Task EditorLoading { get; private set; } = Task.CompletedTask;

    /// <summary>Reads the list. Never throws: a store failure shows on the page.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        IReadOnlyList<ApiSource> list;
        try
        {
            list = await _sources.ListAsync().ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ShowStoreFailure(ex);
            return;
        }

        FileProblem = null;
        var keep = Editor?.Id;
        _suppressOpen = true;
        try
        {
            Sources.Clear();
            foreach (var s in list)
            {
                Sources.Add(s);
            }

            SelectedSource = keep is { } id ? Sources.FirstOrDefault(s => s.Id == id) : null;
        }
        finally
        {
            _suppressOpen = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsEditable))]
    private void Add()
    {
        ErrorMessage = null;
        _suppressOpen = true;
        try
        {
            SelectedSource = null;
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

        if (!_confirm.Confirm(T.Get("Apis.RemoveTitle"), T.Format("Apis.RemoveQuestion", editor.Name)))
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await _sources.RemoveAsync(editor.Id).ConfigureAwait(true);
            await _secrets.RemoveAsync(editor.Id).ConfigureAwait(true);
        }
        catch (LocalMcpException ex)
        {
            ShowStoreFailure(ex);
            return;
        }

        SetEditor(null);
        await LoadAsync().ConfigureAwait(true);
    }

    private bool CanRemove() => IsEditable && Editor is { IsNew: false };

    partial void OnSelectedSourceChanged(ApiSource? value)
    {
        if (_suppressOpen)
        {
            return;
        }

        ErrorMessage = null;
        EditorLoading = value is null ? Task.CompletedTask : OpenAsync(value);
    }

    private async Task OpenAsync(ApiSource source)
    {
        bool hasSecret;
        try
        {
            hasSecret = await _secrets.GetAsync(source.Id, SecretKind.Password).ConfigureAwait(true) is not null;
        }
        catch (LocalMcpException ex)
        {
            // One that cannot be decrypted counts as none: the user enters it again.
            ErrorMessage = T.Format("Apis.StoredSecretUnreadable", CoreText.ForUser(ex));
            hasSecret = false;
        }

        // The user may have picked another source meanwhile.
        if (ReferenceEquals(SelectedSource, source))
        {
            SetEditor(CreateEditor(source, hasSecret));
        }
    }

    /// <summary>An unusable file (Internal) disables the page; anything else is a message.</summary>
    private void ShowStoreFailure(LocalMcpException ex)
    {
        if (ex.Code == ErrorCode.Internal)
        {
            FileProblem = T.Format("Apis.FileProblem", CoreText.ForUser(ex));
            ErrorMessage = null;
        }
        else
        {
            ErrorMessage = $"{ex.Code.ToWire()}: {CoreText.ForUser(ex)}";
        }
    }

    private ApiSourceEditorViewModel CreateEditor(ApiSource? source, bool hasStoredSecret) =>
        new(source, hasStoredSecret, _sources, _secrets, _client);

    private void SetEditor(ApiSourceEditorViewModel? editor)
    {
        if (Editor is { } old)
        {
            old.Saved -= OnEditorSaved;
            old.StoreFailed -= OnEditorStoreFailed;
            old.PropertyChanged -= OnEditorPropertyChanged;
        }

        Editor = editor;
        if (editor is not null)
        {
            editor.Saved += OnEditorSaved;
            editor.StoreFailed += OnEditorStoreFailed;
            editor.PropertyChanged += OnEditorPropertyChanged;
        }
    }

    private void OnEditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ApiSourceEditorViewModel.IsNew))
        {
            RemoveCommand.NotifyCanExecuteChanged();
        }
    }

    private async void OnEditorSaved(object? sender, ApiSource e) => await LoadAsync().ConfigureAwait(true);

    /// <summary>A save failed for a reason other than validation: the file may have become unusable.</summary>
    private async void OnEditorStoreFailed(object? sender, EventArgs e) => await LoadAsync().ConfigureAwait(true);
}
