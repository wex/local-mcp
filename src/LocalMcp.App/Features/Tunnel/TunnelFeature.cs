using System.Windows;
using System.Windows.Controls;
using LocalMcp.App.Composition;
using LocalMcp.App.Features.Clients;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.App.Features.Tunnel;

/// <summary>
/// The tunnel panel as a page of its own (WP 6A), until 6E places <see cref="TunnelPanel"/> in
/// the remote access section of the Clients page; then this page can go.
/// </summary>
internal sealed class TunnelFeature : IFeatureModule
{
    public string Title => T.Get("Tunnel.PageTitle");

    public int Order => 310;

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<IExternalLauncher, ShellExternalLauncher>();
        services.TryAddSingleton<IClipboardService, WpfClipboardService>();
        services.TryAddSingleton<IConfirmationPrompt, MessageBoxConfirmationPrompt>();
    }

    public FrameworkElement CreateView(IServiceProvider services)
    {
        var panel = TunnelPanel.Create(services);
        if (panel is null)
        {
            return new TextBlock { Text = T.Get("Tunnel.NotAvailable"), TextWrapping = TextWrapping.Wrap };
        }

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Border { Child = panel, Margin = new Thickness(0, 0, 12, 12), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left },
        };
    }
}
