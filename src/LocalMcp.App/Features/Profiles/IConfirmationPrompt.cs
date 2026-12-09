using System.Windows;

namespace LocalMcp.App.Features.Profiles;

/// <summary>Asks the user a yes/no question. Behind an interface so view models stay testable.</summary>
internal interface IConfirmationPrompt
{
    bool Confirm(string title, string message);
}

internal sealed class MessageBoxConfirmationPrompt : IConfirmationPrompt
{
    public bool Confirm(string title, string message)
    {
        var owner = Application.Current?.MainWindow;
        var result = owner is null
            ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }
}
