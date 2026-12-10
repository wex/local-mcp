using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Features.Tunnel;

/// <summary>
/// The tunnel panel. Its DataContext is a <see cref="TunnelViewModel"/>; code-behind only
/// mirrors the two <see cref="PasswordBox"/>es, whose text is not bindable.
/// </summary>
/// <remarks>
/// To host it (the Clients page's remote section, WP 6E): <c>TunnelPanel.Create(services)</c>
/// gives a panel with its view model loaded and disposed when the panel unloads; or put
/// <c>&lt;tunnel:TunnelPanel /&gt;</c> in XAML and set its DataContext.
/// </remarks>
internal partial class TunnelPanel : UserControl
{
    private TunnelViewModel? _viewModel;

    public TunnelPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Attach(e.NewValue as TunnelViewModel);
    }

    /// <summary>A panel with a new view model from <paramref name="services"/>, or null when tunnels are not registered.</summary>
    public static TunnelPanel? Create(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<Core.Contracts.ITunnelService>() is null)
        {
            return null;
        }

        var viewModel = ActivatorUtilities.CreateInstance<TunnelViewModel>(services);
        _ = viewModel.LoadAsync();
        var panel = new TunnelPanel { DataContext = viewModel };
        panel.Unloaded += (_, _) => viewModel.Dispose();
        return panel;
    }

    private void Attach(TunnelViewModel? viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = viewModel;
        NgrokTokenBox.Password = string.Empty;
        CloudflareTokenBox.Password = string.Empty;
        if (viewModel is not null)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The view model clears a token once it is used; clear the box with it.
        if (_viewModel is null)
        {
            return;
        }

        if (e.PropertyName == nameof(TunnelViewModel.NgrokToken) && _viewModel.NgrokToken.Length == 0 && NgrokTokenBox.Password.Length > 0)
        {
            NgrokTokenBox.Password = string.Empty;
        }
        else if (e.PropertyName == nameof(TunnelViewModel.CloudflareApiToken) && _viewModel.CloudflareApiToken.Length == 0 && CloudflareTokenBox.Password.Length > 0)
        {
            CloudflareTokenBox.Password = string.Empty;
        }
    }

    private void OnNgrokTokenChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.NgrokToken = NgrokTokenBox.Password;
        }
    }

    private void OnCloudflareTokenChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloudflareApiToken = CloudflareTokenBox.Password;
        }
    }
}
