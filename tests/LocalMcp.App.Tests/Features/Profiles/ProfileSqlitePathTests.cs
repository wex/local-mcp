using System.IO;
using LocalMcp.App.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Profiles;

/// <summary>
/// The SQLite part of the profile editor (PLAN 7j, "Project files"): the database file can be
/// picked; in a portable copy a file in the project's files folder is named by its path in
/// the project, the editor says that it travels, and the connection test opens it wherever
/// the project folder is.
/// </summary>
[EnglishUi]
public sealed class ProfileSqlitePathTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryProfileStore _store = new();
    private readonly InMemorySecretStore _secrets = new();
    private readonly FakeQueryRunner _runner = new();
    private readonly FakePicker _picker = new();
    private readonly List<ServiceProvider> _providers = [];
    private AppPaths _paths;

    public ProfileSqlitePathTests()
    {
        _paths = AppPaths.ForPortable(Path.Combine(_base, "copy-a"), "machine-a");
        Directory.CreateDirectory(_paths.ProjectFilesDirectory!);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Files => _paths.ProjectFilesDirectory!;

    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            provider.Dispose();
        }

        if (Directory.Exists(_base))
        {
            Directory.Delete(_base, recursive: true);
        }
    }

    private ProfileEditorViewModel Editor(AppPaths? paths, IDatabaseFilePicker? picker, IQueryRunner? runner = null, Profile? existing = null)
    {
        var editor = new ProfileEditorViewModel(
            existing, false, false, _store, _secrets, runner ?? _runner, new CoreConnectionInputSplitter(), apis: null, paths, picker);
        if (existing is null)
        {
            editor.Name = "shop";
            editor.Kind = DatabaseKind.Sqlite;
        }

        return editor;
    }

    /// <summary>An empty file is an empty SQLite database.</summary>
    private static string EmptyDatabase(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    /// <summary>The query pipeline and the SQLite driver as the app registers them, for the copy as it is now.</summary>
    private IQueryRunner RealRunner()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_paths);
        services.AddServiceModules(typeof(AppPaths).Assembly);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<IQueryRunner>();
    }

    [Fact]
    public void Only_a_sqlite_profile_has_a_file_to_browse_for()
    {
        var editor = Editor(_paths, _picker);
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.True(editor.CanBrowseDatabase);

        editor.Kind = DatabaseKind.PostgreSql;

        Assert.False(editor.CanBrowseDatabase);
        Assert.Contains(nameof(ProfileEditorViewModel.CanBrowseDatabase), changed);
        _picker.Next = Path.Combine(Files, "shop.db");
        editor.BrowseDatabaseCommand.Execute(null);
        Assert.Equal(0, _picker.Calls);
        Assert.Equal(string.Empty, editor.ConnectionString);

        // Without a dialog there is no button.
        Assert.False(Editor(_paths, picker: null).CanBrowseDatabase);
    }

    [Fact]
    public async Task A_file_picked_in_the_projects_files_folder_is_named_by_its_path_in_the_project()
    {
        var picked = EmptyDatabase(Path.Combine(Files, "data"), "shop.db");
        var editor = Editor(_paths, _picker);
        Assert.Contains(@"Data Source=files\data\shop.db", editor.ConnectionStringExample, StringComparison.Ordinal);
        Assert.Null(editor.DatabaseTravelNote);
        Assert.Null(editor.DatabaseStaysNote);

        _picker.Next = picked;
        editor.BrowseDatabaseCommand.Execute(null);

        // The dialog opened in the project's files folder.
        Assert.Equal(Files, _picker.LastInitialFolder);
        Assert.Equal(@"Data Source=files\data\shop.db", editor.ConnectionString);
        Assert.Contains("travels with the project", editor.DatabaseTravelNote, StringComparison.Ordinal);
        Assert.Null(editor.DatabaseStaysNote);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Null(editor.ErrorMessage);
        Assert.Equal(@"Data Source=files\data\shop.db", Assert.Single(await _store.ListAsync(Ct)).ConnectionString);

        // Browsing again starts next to the database, wherever the project is now.
        _picker.Next = null;
        editor.BrowseDatabaseCommand.Execute(null);
        Assert.Equal(Path.Combine(Files, "data"), _picker.LastInitialFolder);
        Assert.Equal(@"Data Source=files\data\shop.db", editor.ConnectionString);
    }

    [Fact]
    public void A_file_picked_outside_the_project_keeps_its_full_path_and_the_other_settings_stay()
    {
        var outside = EmptyDatabase(Path.Combine(_base, "My Data"), "a;b.db");
        var editor = Editor(_paths, _picker);
        editor.ConnectionString = @"Data Source=files\old.db;Foreign Keys=True";
        Assert.NotNull(editor.DatabaseTravelNote);

        _picker.Next = outside;
        editor.BrowseDatabaseCommand.Execute(null);

        Assert.Equal(Files, _picker.LastInitialFolder);
        Assert.Equal($"Data Source=\"{outside}\";Foreign Keys=True", editor.ConnectionString);
        Assert.Null(editor.DatabaseTravelNote);
        Assert.Contains("works only on this computer", editor.DatabaseStaysNote, StringComparison.Ordinal);

        // And back into the project.
        _picker.Next = EmptyDatabase(Files, "shop.db");
        editor.BrowseDatabaseCommand.Execute(null);
        Assert.Equal(Path.GetDirectoryName(outside), _picker.LastInitialFolder);
        Assert.Equal(@"Data Source=files\shop.db;Foreign Keys=True", editor.ConnectionString);
        Assert.NotNull(editor.DatabaseTravelNote);
        Assert.Null(editor.DatabaseStaysNote);
    }

    [Theory]
    [InlineData(@"Data Source=files\data\shop.db", true, false)]
    [InlineData("files/shop.db", true, false)]
    [InlineData(@"Data Source=files\..\shop.db", false, false)]
    [InlineData(@"Data Source=data\shop.db", false, false)]
    [InlineData("Data Source=:memory:", false, false)]
    [InlineData(@"Data Source=C:\data\shop.db", false, true)]
    [InlineData("", false, false)]
    [InlineData("Host=localhost", false, false)]
    public void The_editor_says_whether_a_typed_path_travels(string connectionString, bool travels, bool stays)
    {
        var editor = Editor(_paths, _picker);
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        editor.ConnectionString = connectionString;
        editor.SplitConnectionInput();

        Assert.Equal(travels, editor.DatabaseTravelNote is not null);
        Assert.Equal(stays, editor.DatabaseStaysNote is not null);
        if (connectionString.Length > 0)
        {
            Assert.Contains(nameof(ProfileEditorViewModel.DatabaseTravelNote), changed);
            Assert.Contains(nameof(ProfileEditorViewModel.DatabaseStaysNote), changed);
        }

        // The notes are about SQLite files only.
        editor.Kind = DatabaseKind.MySql;
        Assert.Null(editor.DatabaseTravelNote);
        Assert.Null(editor.DatabaseStaysNote);
    }

    [Fact]
    public async Task The_connection_test_opens_the_relative_path_before_and_after_a_move()
    {
        var picked = EmptyDatabase(Path.Combine(Files, "data"), "shop.db");
        var editor = Editor(_paths, _picker, RealRunner());
        _picker.Next = picked;
        editor.BrowseDatabaseCommand.Execute(null);

        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal(ConnectionTestState.Succeeded, editor.TestState);
        await editor.SaveCommand.ExecuteAsync(null);
        var saved = Assert.Single(await _store.ListAsync(Ct));

        var target = Path.Combine(_base, "moved copy");
        Directory.Move(_paths.PortableRoot!, target);
        _paths = AppPaths.ForPortable(target, "machine-b");

        var moved = Editor(_paths, _picker, RealRunner(), saved);
        Assert.Equal(@"Data Source=files\data\shop.db", moved.ConnectionString);
        Assert.NotNull(moved.DatabaseTravelNote);
        await moved.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal(ConnectionTestState.Succeeded, moved.TestState);

        // A path that leaves the files folder is refused by the same rule, without naming a place on disk.
        moved.ConnectionString = @"Data Source=files\..\settings\profiles.json";
        await moved.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal(ConnectionTestState.Failed, moved.TestState);
        Assert.StartsWith("USAGE", moved.TestMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(_base, moved.TestMessage, StringComparison.OrdinalIgnoreCase);

        // A missing file is not created by the test.
        moved.ConnectionString = @"Data Source=files\data\new.db";
        await moved.TestConnectionCommand.ExecuteAsync(null);
        Assert.Equal(ConnectionTestState.Failed, moved.TestState);
        Assert.StartsWith("CONNECTION_FAILED", moved.TestMessage, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Files, "data", "new.db")));
    }

    [Fact]
    public async Task An_installed_copy_names_every_picked_file_by_its_full_path()
    {
        var installed = new AppPaths(Path.Combine(_base, "installed", "settings"), Path.Combine(_base, "installed", "data"));
        var picked = EmptyDatabase(Path.Combine(installed.DataDirectory, "files"), "shop.db");
        foreach (var paths in new[] { installed, null })
        {
            var editor = Editor(paths, _picker);
            Assert.Contains(@"Data Source=C:\data\shop.db", editor.ConnectionStringExample, StringComparison.Ordinal);

            _picker.Next = picked;
            editor.BrowseDatabaseCommand.Execute(null);

            Assert.Null(_picker.LastInitialFolder);
            Assert.Equal("Data Source=" + picked, editor.ConnectionString);
            Assert.Null(editor.DatabaseTravelNote);
            Assert.Null(editor.DatabaseStaysNote);

            // A relative path can be typed as before, and is refused when it is used, as before.
            editor.ConnectionString = @"Data Source=files\shop.db";
            Assert.Null(editor.DatabaseTravelNote);
            var runner = new ServiceCollection()
                .AddSingleton(installed)
                .AddServiceModules(typeof(AppPaths).Assembly)
                .BuildServiceProvider();
            _providers.Add(runner);
            var real = Editor(paths, _picker, runner.GetRequiredService<IQueryRunner>());
            real.ConnectionString = @"Data Source=files\shop.db";
            await real.TestConnectionCommand.ExecuteAsync(null);
            Assert.Equal("USAGE: Profile 'shop' must name the SQLite database by an absolute file path.", real.TestMessage);
        }
    }

    [Fact]
    public async Task The_page_hands_the_copys_paths_and_the_dialog_to_its_editors()
    {
        var picked = EmptyDatabase(Files, "shop.db");
        var profile = TestProfiles.Sqlite("local", Path.Combine(_base, "elsewhere.db"));
        await _store.SaveAsync(profile, Ct);
        var page = new ProfilesViewModel(_store, _secrets, _runner, new CoreConnectionInputSplitter(), new NoQuestions(), apis: null, _paths, _picker);
        await page.LoadAsync();

        page.AddCommand.Execute(null);
        var added = page.Editor!;
        added.Kind = DatabaseKind.Sqlite;
        _picker.Next = picked;
        added.BrowseDatabaseCommand.Execute(null);
        Assert.Equal(@"Data Source=files\shop.db", added.ConnectionString);

        page.SelectedProfile = page.Profiles.Single();
        await page.EditorLoading;
        Assert.True(page.Editor!.CanBrowseDatabase);
        Assert.NotNull(page.Editor.DatabaseStaysNote);

        // As the app builds it: the feature registers the dialog, Core the paths.
        var services = new ServiceCollection();
        services.AddSingleton(_paths);
        services.AddSingleton<IProfileStore>(_store);
        services.AddSingleton<ISecretStore>(_secrets);
        services.AddSingleton<IQueryRunner>(_runner);
        new ProfilesFeature().ConfigureServices(services);
        await using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<ProfilesViewModel>();
        resolved.AddCommand.Execute(null);
        resolved.Editor!.Kind = DatabaseKind.Sqlite;
        Assert.True(resolved.Editor.CanBrowseDatabase);
        Assert.Contains(@"files\data\shop.db", resolved.Editor.ConnectionStringExample, StringComparison.Ordinal);
    }

    private sealed class FakePicker : IDatabaseFilePicker
    {
        public string? Next { get; set; }

        public int Calls { get; private set; }

        public string? LastInitialFolder { get; private set; }

        public string? PickDatabase(string? initialFolder)
        {
            Calls++;
            LastInitialFolder = initialFolder;
            return Next;
        }
    }

    private sealed class NoQuestions : IConfirmationPrompt
    {
        public bool Confirm(string title, string message) => false;
    }
}
