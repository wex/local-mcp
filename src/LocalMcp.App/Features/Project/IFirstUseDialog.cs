using System.ComponentModel;
using System.Windows;
using LocalMcp.App.Shell;

namespace LocalMcp.App.Features.Project;

/// <summary>
/// The window of the first-use dialog, behind an interface so that the start-up step and the
/// view model are tested without one. Called on the UI thread.
/// </summary>
internal interface IFirstUseDialog
{
    /// <summary>
    /// Shows the dialog and returns once it has closed: after an answer
    /// (<see cref="FirstUseViewModel.CloseRequested"/>) or because the user closed the window,
    /// which leaves <see cref="FirstUseViewModel.Outcome"/> at <see cref="FirstUseOutcome.Unanswered"/>.
    /// </summary>
    Task ShowAsync(FirstUseViewModel viewModel);

    /// <summary>Tells the user why the app cannot go on, and returns when they have read it.</summary>
    void ShowError(string message);
}

/// <summary>
/// A modal <see cref="FirstUseWindow"/>. The main window does not exist yet (the host has not
/// started), so the dialog has no owner and its own taskbar button.
/// </summary>
internal sealed class WindowFirstUseDialog : IFirstUseDialog
{
    public Task ShowAsync(FirstUseViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var window = new FirstUseWindow(viewModel);

        void Close(object? sender, EventArgs e) => window.Close();

        void KeepOpenWhileBusy(object? sender, CancelEventArgs e) => e.Cancel = viewModel.IsBusy;

        viewModel.CloseRequested += Close;
        window.Closing += KeepOpenWhileBusy;
        try
        {
            // Modal: start-up goes on only when the window has closed. WPF clears
            // Application.MainWindow when this first window closes, so the real main window
            // still becomes it.
            window.ShowDialog();
        }
        finally
        {
            viewModel.CloseRequested -= Close;
            window.Closing -= KeepOpenWhileBusy;
        }

        return Task.CompletedTask;
    }

    public void ShowError(string message) =>
        MessageBox.Show(message, MainWindowViewModel.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
}
