using System.Windows.Controls;

namespace LocalMcp.App.Features.Sharing;

/// <summary>The Sharing page. Everything is bound; no code-behind logic.</summary>
internal partial class SharingView : UserControl
{
    public SharingView(SharingViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
