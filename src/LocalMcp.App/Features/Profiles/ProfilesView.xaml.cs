using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace LocalMcp.App.Features.Profiles;

/// <summary>
/// Code-behind only for what WPF cannot bind: <see cref="PasswordBox.Password"/> is not a
/// dependency property, and the connection-input hook runs when the field loses focus.
/// </summary>
internal partial class ProfilesView : UserControl
{
    private ProfileEditorViewModel? _editor;

    public ProfilesView(ProfilesViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Unloaded += (_, _) => AttachEditor(null);
        Loaded += (_, _) => AttachEditor(viewModel.Editor);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfilesViewModel.Editor))
        {
            AttachEditor(((ProfilesViewModel)DataContext).Editor);
        }
    }

    private void AttachEditor(ProfileEditorViewModel? editor)
    {
        if (_editor is not null)
        {
            _editor.PropertyChanged -= OnEditorPropertyChanged;
        }

        _editor = editor;
        PasswordInput.Password = editor?.Password ?? string.Empty;
        ClientKeyPasswordInput.Password = editor?.ClientKeyPassword ?? string.Empty;
        if (editor is not null)
        {
            editor.PropertyChanged += OnEditorPropertyChanged;
        }
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The editor clears the passwords after a save and sets them when they are split out
        // of the connection string; mirror that into the boxes.
        if (_editor is null)
        {
            return;
        }

        if (e.PropertyName == nameof(ProfileEditorViewModel.Password) && PasswordInput.Password != _editor.Password)
        {
            PasswordInput.Password = _editor.Password;
        }
        else if (e.PropertyName == nameof(ProfileEditorViewModel.ClientKeyPassword)
            && ClientKeyPasswordInput.Password != _editor.ClientKeyPassword)
        {
            ClientKeyPasswordInput.Password = _editor.ClientKeyPassword;
        }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_editor is not null && _editor.Password != PasswordInput.Password)
        {
            _editor.Password = PasswordInput.Password;
        }
    }

    private void OnClientKeyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_editor is not null && _editor.ClientKeyPassword != ClientKeyPasswordInput.Password)
        {
            _editor.ClientKeyPassword = ClientKeyPasswordInput.Password;
        }
    }

    private void OnConnectionStringLostFocus(object sender, RoutedEventArgs e) => _editor?.SplitConnectionInput();
}
