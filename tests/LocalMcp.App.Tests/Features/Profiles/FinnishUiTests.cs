using System.Globalization;
using LocalMcp.App.Features.Folders;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Features.Scripts;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Profiles;

/// <summary>The Profiles, Shared folders and Scripts pages build their text in the UI language (PLAN 7d).</summary>
public sealed class FinnishUiTests
{
    [Fact]
    public void Profile_list_shows_the_write_mode_in_the_ui_language()
    {
        var profile = new Profile { Name = "shop", Kind = DatabaseKind.PostgreSql, ConnectionString = "Host=db", WriteMode = WriteMode.Ask };

        Assert.Equal("PostgreSQL  ·  write: Ask", InCulture("en-US", () => ProfileSummaryConverter.Summary(profile)));
        Assert.Equal("PostgreSQL  ·  kirjoitus: Kysy", InCulture("fi-FI", () => ProfileSummaryConverter.Summary(profile)));
    }

    [Fact]
    public void Validation_messages_are_in_the_ui_language()
    {
        var error = InCulture("fi-FI", () =>
        {
            var editor = new ProfileEditorViewModel(
                null, false, false, new InMemoryProfileStore(), new InMemorySecretStore(), new FakeQueryRunner(), new PassThroughConnectionInputSplitter())
            {
                ConnectionString = "Host=db",
                MaxRowsText = "0",
            };
            editor.TryBuildProfile(out _, out var message);
            return message;
        });

        Assert.Equal(
            "Nimi on pakollinen." + Environment.NewLine + "Rivejä enintään: arvon on oltava kokonaisluku, joka on suurempi kuin 0.",
            error);
    }

    [Fact]
    public void Folder_and_script_editors_are_in_the_ui_language()
    {
        var (folderHeading, access, scriptHeading) = InCulture("fi-FI", () =>
        {
            var folders = new FoldersViewModel(new InMemorySharedFolders(), new NoDialogs());
            folders.AddCommand.Execute(null);
            var item = new SharedFolderItem(new SharedFolder { Name = "exports", Path = @"C:\Data", Access = FolderAccess.ReadWrite });
            var script = new ScriptEditorViewModel(null, new InMemoryScriptLibrary(), new NoDialogs());
            return (folders.Heading, item.AccessLabel, script.Heading);
        });

        Assert.Equal("Jaa kansio", folderHeading);
        Assert.Equal("Luku ja kirjoitus", access);
        Assert.Equal("Uusi skripti", scriptHeading);
    }

    private static T InCulture<T>(string culture, Func<T> action)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            return action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    private sealed class NoDialogs : IFolderDialogs, IConfirmationPrompt
    {
        public string? PickFolder(string? initialFolder) => null;

        public bool Confirm(string title, string message) => false;
    }
}
