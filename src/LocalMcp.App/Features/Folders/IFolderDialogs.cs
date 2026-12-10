using System.IO;
using System.Windows;
using LocalMcp.App.Localization;
using Microsoft.Win32;

namespace LocalMcp.App.Features.Folders;

/// <summary>The dialogs the Folders page opens. Behind an interface so the view model stays testable.</summary>
internal interface IFolderDialogs
{
    /// <summary>Lets the user pick a folder; null when cancelled.</summary>
    string? PickFolder(string? initialFolder);

    bool Confirm(string title, string message);
}

internal sealed class WpfFolderDialogs : IFolderDialogs
{
    public string? PickFolder(string? initialFolder)
    {
        var dialog = new OpenFolderDialog
        {
            Title = T.Get("Folders.PickFolderTitle"),
            Multiselect = false,
        };
        if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder))
        {
            dialog.InitialDirectory = initialFolder;
        }

        var owner = Application.Current?.MainWindow;
        var picked = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return picked == true ? dialog.FolderName : null;
    }

    public bool Confirm(string title, string message)
    {
        var owner = Application.Current?.MainWindow;
        var result = owner is null
            ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }
}
