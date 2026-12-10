using System.Windows.Controls;

namespace LocalMcp.App.Features.Workspace;

/// <summary>The Workspace settings page. Everything is bound; no code-behind logic.</summary>
internal partial class WorkspaceView : UserControl
{
    public WorkspaceView(WorkspaceSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
