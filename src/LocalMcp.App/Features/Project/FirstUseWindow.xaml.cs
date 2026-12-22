using System.Windows;

namespace LocalMcp.App.Features.Project;

/// <summary>
/// The first-use dialog's window (PLAN 7j). Closing it without an answer exits the app; the
/// start-up step reads that from the view model.
/// </summary>
internal partial class FirstUseWindow : Window
{
    public FirstUseWindow(FirstUseViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
