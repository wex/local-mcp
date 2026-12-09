using System.Windows.Controls;

namespace LocalMcp.App.Features.Clients;

internal partial class ClientsView : UserControl
{
    public ClientsView(ClientsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
