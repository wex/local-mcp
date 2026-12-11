using System.Windows.Controls;

namespace LocalMcp.App.Features.Scripts;

internal partial class ScriptsView : UserControl
{
    public ScriptsView(ScriptsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;

        // The Python section follows the runtime's status only while the page is shown.
        Loaded += (_, _) => viewModel.Python.StartListening();
        Unloaded += (_, _) => viewModel.Python.StopListening();
    }
}
