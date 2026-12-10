using LocalMcp.App.Features.Folders;
using LocalMcp.App.Localization;
using LocalMcp.App.Tests.Features.Profiles;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Folders;

[EnglishUi]
public sealed class FoldersViewModelTests
{
    private readonly FakeDialogs _dialogs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SharedFolder Folder(string name, string path = @"C:\Data\Exports", FolderAccess access = FolderAccess.ReadOnly) =>
        new() { Name = name, Path = path, Access = access };

    [Fact]
    public async Task Load_lists_the_folders_and_opens_nothing()
    {
        var store = new InMemorySharedFolders(Folder("exports", access: FolderAccess.ReadWrite), Folder("imports", @"C:\Data\In"));
        var vm = new FoldersViewModel(store, _dialogs);

        await vm.LoadAsync();

        Assert.Equal(["exports", "imports"], vm.Folders.Select(f => f.Name));
        Assert.Equal(["Read-write", "Read-only"], vm.Folders.Select(f => f.AccessLabel));
        Assert.False(vm.IsEditing);
        Assert.Null(vm.ListError);
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task Add_with_browse_suggests_a_name_and_saves_read_only_by_default()
    {
        var store = new InMemorySharedFolders();
        var vm = new FoldersViewModel(store, _dialogs);
        await vm.LoadAsync();

        vm.AddCommand.Execute(null);
        Assert.True(vm.IsEditing);
        Assert.True(vm.IsNew);
        Assert.Equal("Share a folder", vm.Heading);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.True(vm.IsReadOnlyAccess);

        _dialogs.NextFolder = @"C:\Users\me\Sales Reports 2026";
        vm.BrowseCommand.Execute(null);
        Assert.Equal(@"C:\Users\me\Sales Reports 2026", vm.FolderPath);
        Assert.Equal("Sales-Reports-2026", vm.Name);
        Assert.Equal("Sales-Reports-2026/<path inside the folder>", vm.AgentPathPattern);
        Assert.Equal("Sales-Reports-2026/orders.csv", vm.AgentPathExample);
        Assert.True(vm.SaveCommand.CanExecute(null));

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        var saved = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal("Sales-Reports-2026", saved.Name);
        Assert.Equal(@"C:\Users\me\Sales Reports 2026", saved.Path);
        Assert.Equal(FolderAccess.ReadOnly, saved.Access);
        Assert.False(vm.IsNew);
        Assert.Equal(saved.Id, vm.SelectedFolder?.Id);
        Assert.Contains("read files", vm.InfoMessage, StringComparison.Ordinal);
        Assert.True(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public void Browse_keeps_a_name_the_user_typed_and_cancel_changes_nothing()
    {
        var vm = new FoldersViewModel(new InMemorySharedFolders(), _dialogs);
        vm.AddCommand.Execute(null);
        vm.Name = "mine";

        _dialogs.NextFolder = null;
        vm.BrowseCommand.Execute(null);
        Assert.Equal(string.Empty, vm.FolderPath);

        _dialogs.NextFolder = @"D:\Exports";
        vm.BrowseCommand.Execute(null);
        Assert.Equal(@"D:\Exports", vm.FolderPath);
        Assert.Equal("mine", vm.Name);
    }

    [Fact]
    public async Task Read_write_access_is_saved()
    {
        var store = new InMemorySharedFolders();
        var vm = new FoldersViewModel(store, _dialogs);
        vm.AddCommand.Execute(null);
        vm.FolderPath = @"D:\Out";
        vm.Name = "out";
        vm.IsReadWriteAccess = true;
        Assert.False(vm.IsReadOnlyAccess);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(FolderAccess.ReadWrite, Assert.Single(await store.ListAsync(Ct)).Access);
        Assert.Contains("read and create files", vm.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validation_errors_are_shown_inline_and_nothing_is_saved()
    {
        var store = new RejectingFolders("'a b' is not a valid name. Use 1-64 characters.");
        var vm = new FoldersViewModel(store, _dialogs);
        vm.AddCommand.Execute(null);
        vm.FolderPath = @"D:\Out";
        vm.Name = "a b";

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal("'a b' is not a valid name. Use 1-64 characters.", vm.ErrorMessage);
        Assert.True(vm.IsNew);
        Assert.True(vm.IsEditing);
        Assert.Null(vm.InfoMessage);

        // A new attempt clears the old message.
        store.Message = null;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Selecting_a_folder_opens_it_and_edits_keep_its_id()
    {
        var folder = Folder("exports");
        var store = new InMemorySharedFolders(folder);
        var vm = new FoldersViewModel(store, _dialogs);
        await vm.LoadAsync();

        vm.SelectedFolder = vm.Folders[0];
        Assert.True(vm.IsEditing);
        Assert.False(vm.IsNew);
        Assert.Equal("Shared folder 'exports'", vm.Heading);
        Assert.Equal(folder.Path, vm.FolderPath);

        vm.Name = "renamed";
        vm.IsReadWriteAccess = true;
        await vm.SaveCommand.ExecuteAsync(null);

        var saved = Assert.Single(await store.ListAsync(Ct));
        Assert.Equal(folder.Id, saved.Id);
        Assert.Equal("renamed", saved.Name);
        Assert.Equal(FolderAccess.ReadWrite, saved.Access);
        Assert.Equal(folder.Id, vm.SelectedFolder?.Id);
    }

    [Fact]
    public async Task Cancel_restores_the_selected_folder_or_closes_a_new_one()
    {
        var store = new InMemorySharedFolders(Folder("exports"));
        var vm = new FoldersViewModel(store, _dialogs);
        await vm.LoadAsync();
        vm.SelectedFolder = vm.Folders[0];
        vm.Name = "changed";

        vm.CancelCommand.Execute(null);
        Assert.Equal("exports", vm.Name);
        Assert.True(vm.IsEditing);

        vm.AddCommand.Execute(null);
        vm.CancelCommand.Execute(null);
        Assert.False(vm.IsEditing);
        Assert.Null(vm.SelectedFolder);
    }

    [Fact]
    public async Task Remove_asks_first_and_then_stops_sharing()
    {
        var store = new InMemorySharedFolders(Folder("exports"), Folder("imports", @"C:\In"));
        var vm = new FoldersViewModel(store, _dialogs);
        await vm.LoadAsync();
        vm.SelectedFolder = vm.Folders[0];

        _dialogs.Answer = false;
        await vm.RemoveCommand.ExecuteAsync(null);
        Assert.Equal(2, (await store.ListAsync(Ct)).Count);
        Assert.Contains("Stop sharing 'exports'", _dialogs.LastQuestion, StringComparison.Ordinal);
        Assert.Contains("not touched", _dialogs.LastQuestion, StringComparison.Ordinal);

        _dialogs.Answer = true;
        await vm.RemoveCommand.ExecuteAsync(null);
        Assert.Equal(["imports"], (await store.ListAsync(Ct)).Select(f => f.Name));
        Assert.Equal(["imports"], vm.Folders.Select(f => f.Name));
        Assert.False(vm.IsEditing);
        Assert.False(vm.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_unreadable_settings_file_is_shown_on_the_list()
    {
        var store = new RejectingFolders("The shared folders file 'x' cannot be used: it is not valid JSON.", ErrorCode.Internal);
        var vm = new FoldersViewModel(store, _dialogs);

        await vm.LoadAsync();

        Assert.Contains("cannot be used", vm.ListError, StringComparison.Ordinal);
        Assert.Empty(vm.Folders);
    }

    [Fact]
    public void Access_explanations_say_what_agents_can_do()
    {
        Assert.Contains("read", T.Get("Folders.ReadOnlyExplanation"), StringComparison.Ordinal);
        Assert.Contains("cannot create or change", T.Get("Folders.ReadOnlyExplanation"), StringComparison.Ordinal);
        Assert.Contains("create new files", T.Get("Folders.ReadWriteExplanation"), StringComparison.Ordinal);
        Assert.Contains("overwrite", T.Get("Folders.ReadWriteExplanation"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Data\Exports", "Exports")]
    [InlineData(@"C:\Data\Sales Reports (2026)\", "Sales-Reports-2026")]
    [InlineData(@"\\nas\share\my.data_set-1", "my.data_set-1")]
    [InlineData(@"C:\Data\...", "folder")]
    [InlineData(@"C:\Data\äöå", "folder")]
    public void Suggested_names_follow_the_name_rule(string path, string expected) =>
        Assert.Equal(expected, FoldersViewModel.SuggestName(path));

    [Fact]
    public void Feature_sits_between_activity_and_clients()
    {
        var feature = new FoldersFeature();
        Assert.Equal("Shared folders", feature.Title);
        Assert.InRange(feature.Order, 201, 299);
    }

    private sealed class FakeDialogs : IFolderDialogs
    {
        public string? NextFolder { get; set; }

        public bool Answer { get; set; } = true;

        public string? LastQuestion { get; private set; }

        public string? PickFolder(string? initialFolder) => NextFolder;

        public bool Confirm(string title, string message)
        {
            LastQuestion = message;
            return Answer;
        }
    }

    /// <summary>Fails saves (and lists, for Internal) with a given message while it is set.</summary>
    private sealed class RejectingFolders(string? message, ErrorCode code = ErrorCode.Usage) : ISharedFolders
    {
        private readonly InMemorySharedFolders _inner = new();

        public string? Message { get; set; } = message;

        public event EventHandler? Changed
        {
            add => _inner.Changed += value;
            remove => _inner.Changed -= value;
        }

        public Task<IReadOnlyList<SharedFolder>> ListAsync(CancellationToken cancellationToken = default) =>
            code == ErrorCode.Internal && Message is { } m ? throw new LocalMcpException(code, m) : _inner.ListAsync(cancellationToken);

        public Task SaveAsync(SharedFolder folder, CancellationToken cancellationToken = default) =>
            Message is { } m ? throw new LocalMcpException(code, m) : _inner.SaveAsync(folder, cancellationToken);

        public Task RemoveAsync(Guid id, CancellationToken cancellationToken = default) => _inner.RemoveAsync(id, cancellationToken);

        public Task<ResolvedPath> ResolveAsync(string path, FileIntent intent, bool overwrite, CancellationToken cancellationToken = default) =>
            _inner.ResolveAsync(path, intent, overwrite, cancellationToken);

        public Task<SharedListing> ListFilesAsync(string path, int maxEntries, CancellationToken cancellationToken = default) =>
            _inner.ListFilesAsync(path, maxEntries, cancellationToken);
    }
}
