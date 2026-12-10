using System.Windows.Controls;

namespace LocalMcp.App.Features.Clients;

internal partial class ClientsView : UserControl
{
    public ClientsView(ClientsViewModel viewModel, HttpClientsViewModel http)
    {
        ArgumentNullException.ThrowIfNull(http);
        InitializeComponent();
        DataContext = viewModel;
        HttpSection.DataContext = http;
        Unloaded += (_, _) => http.Dispose();
    }
}
