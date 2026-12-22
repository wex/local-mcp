using System.IO;
using LocalMcp.App.Features.Folders;
using LocalMcp.App.Tests.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Folders;

/// <summary>
/// The Shared folders page in a portable copy (PLAN 7j, "Project files"), over the real store:
/// the project's files folder is shared in one click, a folder inside it is stored by its path
/// in the project and says that it travels, and the share is still there after a move.
/// </summary>
[EnglishUi]
public sealed class FoldersPortableTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
    private readonly RecordingDialogs _dialogs = new();
    private readonly List<ServiceProvider> _providers = [];
    private AppPaths _paths;

    public FoldersPortableTests()
    {
        _paths = AppPaths.ForPortable(Path.Combine(_base, "copy-a"), "machine-a");
        Directory.CreateDirectory(_paths.SettingsDirectory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Files => _paths.ProjectFilesDirectory!;

    public void Dispose()
    {
        CloseStores();
        if (Directory.Exists(_base))
        {
            Directory.Delete(_base, recursive: true);
        }
    }

    /// <summary>The store the app registers, for the copy as it is now.</summary>
    private ISharedFolders Store()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_paths);
        services.AddServiceModules(typeof(AppPaths).Assembly);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider.GetRequiredService<ISharedFolders>();
    }

    private void CloseStores()
    {
        foreach (var provider in _providers)
        {
            provider.Dispose();
        }

        _providers.Clear();
    }

    private async Task<(FoldersViewModel ViewModel, ISharedFolders Store)> OpenAsync()
    {
        var store = Store();
        var vm = new FoldersViewModel(store, _dialogs, _paths);
        await vm.LoadAsync();
        return (vm, store);
    }

    [Fact]
    public async Task One_click_creates_and_shares_the_projects_files_folder_read_only()
    {
        var (vm, store) = await OpenAsync();
        Assert.True(vm.IsPortable);
        Assert.False(Directory.Exists(Files));

        await vm.ShareProjectFilesCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.True(Directory.Exists(Files));
        var saved = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal("files", saved.Name);
        Assert.Equal("files", saved.Path);
        Assert.Equal(FolderAccess.ReadOnly, saved.Access);

        // It is open in the editor, shown as stored, and says that it travels.
        Assert.True(vm.IsEditing);
        Assert.False(vm.IsNew);
        Assert.Equal(saved.Id, vm.SelectedFolder?.Id);
        Assert.Equal("files", vm.FolderPath);
        Assert.Contains("travels with the project", vm.TravelNote, StringComparison.Ordinal);
        Assert.Null(vm.StaysNote);
        Assert.Contains("read files", vm.InfoMessage, StringComparison.Ordinal);
        var item = Assert.Single(vm.Folders);
        Assert.Equal("files", item.Path);
        Assert.True(item.TravelsWithProject);

        // The access can be changed in place; the path stays relative.
        vm.IsReadWriteAccess = true;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        var changed = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal("files", changed.Path);
        Assert.Equal(FolderAccess.ReadWrite, changed.Access);
    }

    [Fact]
    public async Task A_second_click_opens_the_folder_that_is_already_shared()
    {
        var (vm, store) = await OpenAsync();
        await vm.ShareProjectFilesCommand.ExecuteAsync(null);
        vm.SelectedFolder = null;
        Assert.False(vm.IsEditing);

        await vm.ShareProjectFilesCommand.ExecuteAsync(null);

        Assert.Single(await store.ListAsync(Ct));
        Assert.True(vm.IsEditing);
        Assert.False(vm.IsNew);
        Assert.Equal("files", vm.FolderPath);
    }

    [Fact]
    public async Task One_click_takes_the_next_free_name()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_base, "elsewhere")).FullName;
        var store = Store();
        await store.SaveAsync(new SharedFolder { Name = "Files", Path = elsewhere }, Ct);
        var vm = new FoldersViewModel(store, _dialogs, _paths);
        await vm.LoadAsync();

        await vm.ShareProjectFilesCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(["Files", "files-2"], (await store.ListAsync(Ct)).Select(f => f.Name));
        Assert.Equal("files", (await store.ListAsync(Ct))[1].Path);

        // The other folder is outside the project, and the page says what that means.
        vm.SelectedFolder = vm.Folders.Single(f => f.Name == "Files");
        Assert.Equal(elsewhere, vm.FolderPath);
        Assert.False(vm.SelectedFolder!.TravelsWithProject);
        Assert.Null(vm.TravelNote);
        Assert.Contains("only on this computer", vm.StaysNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_one_click_leaves_the_form_open_with_the_reason()
    {
        // A file where the folder should be.
        Directory.CreateDirectory(_paths.ProjectDirectory!);
        await File.WriteAllTextAsync(Files, "not a folder", Ct);
        var (vm, store) = await OpenAsync();

        await vm.ShareProjectFilesCommand.ExecuteAsync(null);

        Assert.Contains("could not be created", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.True(vm.IsEditing);
        Assert.True(vm.IsNew);
        Assert.Equal("files", vm.FolderPath);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task A_folder_picked_inside_the_files_folder_is_stored_by_its_path_in_the_project()
    {
        var data = Directory.CreateDirectory(Path.Combine(Files, "Sales Data")).FullName;
        var (vm, store) = await OpenAsync();
        vm.AddCommand.Execute(null);

        _dialogs.NextFolder = data;
        vm.BrowseCommand.Execute(null);

        // The picker opened in the project's files folder.
        Assert.Equal(Files, _dialogs.LastInitialFolder);
        Assert.Equal(@"files\Sales Data", vm.FolderPath);
        Assert.Equal("Sales-Data", vm.Name);
        Assert.NotNull(vm.TravelNote);
        Assert.Null(vm.StaysNote);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(@"files\Sales Data", Assert.Single(await store.ListAsync(Ct)).Path);
        Assert.Equal(@"files\Sales Data", vm.FolderPath);

        // Browsing again starts from where the folder is now.
        vm.BrowseCommand.Execute(null);
        Assert.Equal(data, _dialogs.LastInitialFolder);
    }

    [Fact]
    public async Task The_shared_folder_is_still_there_after_the_project_moved()
    {
        var data = Directory.CreateDirectory(Path.Combine(Files, "data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(data, "orders.csv"), "a\n1\n", Ct);
        var (vm, _) = await OpenAsync();
        vm.AddCommand.Execute(null);
        _dialogs.NextFolder = data;
        vm.BrowseCommand.Execute(null);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);

        CloseStores();
        var target = Path.Combine(_base, "moved copy");
        Directory.Move(_paths.PortableRoot!, target);
        _paths = AppPaths.ForPortable(target, "machine-b");

        var (moved, store) = await OpenAsync();
        var item = Assert.Single(moved.Folders);
        Assert.Equal(@"files\data", item.Path);
        Assert.True(item.TravelsWithProject);
        var resolved = await store.ResolveAsync("data/orders.csv", FileIntent.Read, false, Ct);
        Assert.StartsWith(target, resolved.FullPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("a\n1\n", await File.ReadAllTextAsync(resolved.FullPath, Ct));
    }

    [Fact]
    public async Task A_full_path_typed_into_the_files_folder_is_saved_as_the_path_in_the_project()
    {
        var data = Directory.CreateDirectory(Path.Combine(Files, "data")).FullName;
        var (vm, store) = await OpenAsync();
        vm.AddCommand.Execute(null);
        vm.FolderPath = data + Path.DirectorySeparatorChar;
        vm.Name = "data";
        Assert.Null(vm.StaysNote);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(@"files\data", Assert.Single(await store.ListAsync(Ct)).Path);
        Assert.Equal(@"files\data", vm.FolderPath);
        Assert.NotNull(vm.TravelNote);
    }

    [Fact]
    public async Task A_folder_picked_outside_the_project_keeps_its_full_path()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_base, "outside")).FullName;
        var (vm, store) = await OpenAsync();
        vm.AddCommand.Execute(null);
        Assert.Null(vm.TravelNote);
        Assert.Null(vm.StaysNote);

        _dialogs.NextFolder = outside;
        vm.BrowseCommand.Execute(null);

        Assert.Equal(outside, vm.FolderPath);
        Assert.Null(vm.TravelNote);
        Assert.Contains("does not travel with the project", vm.StaysNote, StringComparison.Ordinal);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        var saved = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(outside, saved.Path);
        Assert.False(Assert.Single(vm.Folders).TravelsWithProject);
    }

    [Theory]
    [InlineData(@"files\..\settings", "is not a valid path in the project's files folder")]
    [InlineData("settings", "is not an absolute folder path")]
    [InlineData(@"files\missing", "does not exist")]
    public async Task What_the_store_refuses_is_shown_and_not_saved(string path, string expected)
    {
        Directory.CreateDirectory(Files);
        var (vm, store) = await OpenAsync();
        vm.AddCommand.Execute(null);
        vm.FolderPath = path;
        vm.Name = "x";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Contains(expected, vm.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(_base, vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.IsNew);
        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task The_rest_of_the_project_cannot_be_shared_from_the_page()
    {
        Directory.CreateDirectory(_paths.MachineDirectory);
        var (vm, store) = await OpenAsync();

        foreach (var folder in new[] { _paths.ProjectDirectory!, _paths.SettingsDirectory, _paths.MachineDirectory, _paths.PortableRoot! })
        {
            vm.AddCommand.Execute(null);
            _dialogs.NextFolder = folder;
            vm.BrowseCommand.Execute(null);
            Assert.Equal(folder, vm.FolderPath);
            vm.Name = "x";

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Contains("this project's own folder", vm.ErrorMessage, StringComparison.Ordinal);
        }

        Assert.Empty(await store.ListAsync(Ct));
    }

    [Fact]
    public async Task An_installed_copy_has_no_project_files_to_share()
    {
        var installed = new AppPaths(Path.Combine(_base, "installed", "settings"), Path.Combine(_base, "installed", "data"));
        var store = new InMemorySharedFolders();
        foreach (var vm in new[] { new FoldersViewModel(store, _dialogs, installed), new FoldersViewModel(store, _dialogs) })
        {
            await vm.LoadAsync();
            Assert.False(vm.IsPortable);

            await vm.ShareProjectFilesCommand.ExecuteAsync(null);
            Assert.False(vm.IsEditing);
            Assert.Empty(await store.ListAsync(Ct));

            // Browsing starts nowhere in particular, and no path is called travelling or staying.
            vm.AddCommand.Execute(null);
            _dialogs.NextFolder = null;
            vm.BrowseCommand.Execute(null);
            Assert.Null(_dialogs.LastInitialFolder);
            vm.FolderPath = "files";
            Assert.Null(vm.TravelNote);
            vm.FolderPath = @"C:\Data\Exports";
            Assert.Null(vm.StaysNote);
        }
    }

    private sealed class RecordingDialogs : IFolderDialogs
    {
        public string? NextFolder { get; set; }

        public string? LastInitialFolder { get; private set; }

        public string? PickFolder(string? initialFolder)
        {
            LastInitialFolder = initialFolder;
            return NextFolder;
        }

        public bool Confirm(string title, string message) => true;
    }
}
