using System.Windows.Controls;

namespace LocalMcp.App.Features.Folders;

/// <summary>The Shared folders page. Everything is bound; no code-behind logic.</summary>
internal partial class FoldersView : UserControl
{
    public FoldersView(FoldersViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
