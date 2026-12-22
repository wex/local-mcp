using System.IO;
using System.Windows;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using Microsoft.Win32;

namespace LocalMcp.App.Features.Sharing;

/// <summary>The file dialogs of the Sharing page, behind an interface so the view models stay testable.</summary>
internal interface ISharingDialogs
{
    /// <summary>Asks where to save a package (the dialog asks before replacing a file); null when cancelled.</summary>
    string? PickSaveFile(string suggestedName);

    /// <summary>Asks for a package to open; null when cancelled.</summary>
    string? PickOpenFile();

    /// <summary>Asks where to save a portable copy, a zip (the dialog asks before replacing a file); null when cancelled.</summary>
    string? PickPortableCopyFile(string suggestedName);

    /// <summary>Shows the "Create a portable copy" dialog and returns when it is closed.</summary>
    void ShowPortableCopy(PortableCopyViewModel dialog);
}

internal sealed class WpfSharingDialogs : ISharingDialogs
{
    private static string Filter => T.Format("Sharing.FileFilter", "*" + ProjectPackageFormat.FileExtension);

    public string? PickSaveFile(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = T.Get("Sharing.SaveDialogTitle"),
            Filter = Filter,
            DefaultExt = ProjectPackageFormat.FileExtension,
            AddExtension = true,
            OverwritePrompt = true,
            FileName = suggestedName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return Show(dialog) ? dialog.FileName : null;
    }

    public string? PickOpenFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = T.Get("Sharing.OpenDialogTitle"),
            Filter = Filter,
            CheckFileExists = true,
            Multiselect = false,
        };
        return Show(dialog) && File.Exists(dialog.FileName) ? dialog.FileName : null;
    }

    public string? PickPortableCopyFile(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = T.Get("Sharing.PortableSaveDialogTitle"),
            Filter = T.Format("Sharing.PortableFileFilter", "*.zip"),
            DefaultExt = ".zip",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = suggestedName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return Show(dialog) ? dialog.FileName : null;
    }

    public void ShowPortableCopy(PortableCopyViewModel dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var window = new PortableCopyWindow(dialog);
        if (Application.Current?.MainWindow is { IsLoaded: true } owner)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        window.ShowDialog();
    }

    private static bool Show(CommonDialog dialog)
    {
        var owner = Application.Current?.MainWindow;
        return (owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true;
    }
}
