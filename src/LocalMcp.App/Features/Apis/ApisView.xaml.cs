using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace LocalMcp.App.Features.Apis;

/// <summary>
/// Code-behind only for what WPF cannot bind: <see cref="PasswordBox.Password"/> is not a
/// dependency property.
/// </summary>
internal partial class ApisView : UserControl
{
    private ApiSourceEditorViewModel? _editor;

    public ApisView(ApisViewModel viewModel)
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
        if (e.PropertyName == nameof(ApisViewModel.Editor))
        {
            AttachEditor(((ApisViewModel)DataContext).Editor);
        }
    }

    private void AttachEditor(ApiSourceEditorViewModel? editor)
    {
        if (_editor is not null)
        {
            _editor.PropertyChanged -= OnEditorPropertyChanged;
        }

        _editor = editor;
        SecretInput.Password = editor?.Secret ?? string.Empty;
        if (editor is not null)
        {
            editor.PropertyChanged += OnEditorPropertyChanged;
        }
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The editor clears the secret after a save; mirror that into the box.
        if (_editor is not null && e.PropertyName == nameof(ApiSourceEditorViewModel.Secret) && SecretInput.Password != _editor.Secret)
        {
            SecretInput.Password = _editor.Secret;
        }
    }

    private void OnSecretChanged(object sender, RoutedEventArgs e)
    {
        if (_editor is not null && _editor.Secret != SecretInput.Password)
        {
            _editor.Secret = SecretInput.Password;
        }
    }
}
