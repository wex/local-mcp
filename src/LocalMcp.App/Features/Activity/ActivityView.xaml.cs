using System.Windows.Controls;

namespace LocalMcp.App.Features.Activity;

internal partial class ActivityView : UserControl
{
    public ActivityView(ActivityViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;

        // The view model lives as long as this view. Listen to the log only while the view is
        // in the visual tree, so a page the shell has left behind does not stay subscribed.
        Loaded += (_, _) => viewModel.StartListening();
        Unloaded += (_, _) => viewModel.StopListening();
    }
}
