using System.Windows.Controls;

namespace LocalMcp.App.Features.Sharing;

/// <summary>The content of the "Create a portable copy" dialog. Everything is bound; no code-behind logic.</summary>
internal partial class PortableCopyView : UserControl
{
    public PortableCopyView(PortableCopyViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
