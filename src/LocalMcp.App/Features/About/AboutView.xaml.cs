using System.Windows;
using System.Windows.Controls;

namespace LocalMcp.App.Features.About;

/// <summary>The About page. Everything is bound; the code-behind only follows the updater while the page is shown.</summary>
internal partial class AboutView : UserControl
{
    public AboutView(AboutViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        Loaded += (_, _) => viewModel.Attach();
        Unloaded += (_, _) => viewModel.Detach();
    }
}
