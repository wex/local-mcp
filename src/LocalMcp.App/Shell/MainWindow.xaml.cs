using System.Windows;

namespace LocalMcp.App.Shell;

public partial class MainWindow : Window
{
    public MainWindow(MainWindowViewModel viewModel)
    {
        // Before the markup is loaded, so that the bound title is there from the start.
        DataContext = viewModel;
        InitializeComponent();
    }
}
