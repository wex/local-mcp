using System.Windows.Controls;

namespace LocalMcp.App.Features.Scripts;

internal partial class ScriptsView : UserControl
{
    public ScriptsView(ScriptsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
