using System.IO;
using System.Windows;
using LocalMcp.App.Localization;
using Microsoft.Win32;

namespace LocalMcp.App.Features.Profiles;

/// <summary>Lets the user pick a SQLite database file. Behind an interface so the view model stays testable.</summary>
internal interface IDatabaseFilePicker
{
    /// <summary>The full path of an existing file, or null when cancelled.</summary>
    string? PickDatabase(string? initialFolder);
}

internal sealed class WpfDatabaseFilePicker : IDatabaseFilePicker
{
    public string? PickDatabase(string? initialFolder)
    {
        var dialog = new OpenFileDialog
        {
            Title = T.Get("Profiles.PickDatabaseTitle"),
            Filter = $"{T.Get("Profiles.PickDatabaseSqlite")}|*.db;*.db3;*.sqlite;*.sqlite3|{T.Get("Profiles.PickDatabaseAll")}|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (!string.IsNullOrWhiteSpace(initialFolder) && Directory.Exists(initialFolder))
        {
            dialog.InitialDirectory = initialFolder;
        }

        var owner = Application.Current?.MainWindow;
        var picked = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return picked == true ? dialog.FileName : null;
    }
}
