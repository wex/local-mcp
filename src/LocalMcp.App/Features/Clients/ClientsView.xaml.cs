using System.Windows;
using System.Windows.Controls;

namespace LocalMcp.App.Features.Clients;

internal partial class ClientsView : UserControl
{
    /// <param name="viewModel">The bridge clients.</param>
    /// <param name="http">The HTTP section.</param>
    /// <param name="remote">The remote access section, or null in a build without remote access settings.</param>
    public ClientsView(ClientsViewModel viewModel, HttpClientsViewModel http, RemoteAccessViewModel? remote = null)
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

        Unloaded += (_, _) =>
        {
            http.Dispose();
            remote?.Dispose();
        };
    }
}
