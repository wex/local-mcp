using System.Windows;
using System.Windows.Controls;

namespace LocalMcp.App.Features.Clients;

internal partial class ClientsView : UserControl
{
    /// <param name="viewModel">The bridge clients.</param>
    /// <param name="http">The HTTP section.</param>
    /// <param name="remote">The remote access section, or null in a build without remote access settings.</param>
    /// <param name="tunnelPanel">The tunnel panel (WP 6A), shown above the manual tunnel guides; null without tunnel services.</param>
    public ClientsView(ClientsViewModel viewModel, HttpClientsViewModel http, RemoteAccessViewModel? remote = null, FrameworkElement? tunnelPanel = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        InitializeComponent();
        DataContext = viewModel;
        HttpSection.DataContext = http;
        if (remote is null)
        {
            RemoteSection.Visibility = Visibility.Collapsed;
            RemoteUnavailable.Visibility = Visibility.Visible;
        }
        else
        {
            RemoteSection.DataContext = remote;
        }

        if (tunnelPanel is null)
        {
            TunnelHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            // The panel keeps its own DataContext (a TunnelViewModel) and draws its own cards.
            TunnelHost.Content = tunnelPanel;
        }

        Unloaded += (_, _) =>
        {
            http.Dispose();
            remote?.Dispose();
        };
    }

    /// <summary>The tunnel panel placed in the remote section, or null.</summary>
    internal FrameworkElement? TunnelPanel => TunnelHost.Content as FrameworkElement;

    /// <summary>Whether the manual "Run a tunnel" guides are shown (only for the manual tunnel provider).</summary>
    internal bool ShowsManualTunnelGuides => ManualTunnelGuides.Visibility == Visibility.Visible;
}
