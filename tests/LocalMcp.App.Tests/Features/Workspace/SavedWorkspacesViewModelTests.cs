using System.Globalization;
using System.IO;
using LocalMcp.App.Features.Workspace;
using LocalMcp.App.Localization;
using LocalMcp.App.Tests.Features.Scripts;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Workspace;

public sealed class SavedWorkspacesViewModelTests
{
    private const long MiB = 1024L * 1024;

    private static readonly DateTimeOffset When = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    private static (SavedWorkspacesViewModel Vm, InMemorySavedWorkspaces Store, RecordingConfirmation Confirm) Create(params SavedWorkspaceInfo[] items)
    {
        var store = new InMemorySavedWorkspaces(items);
        var confirm = new RecordingConfirmation();
        return (new SavedWorkspacesViewModel(store, confirm), store, confirm);
    }

    [Fact]
    public async Task Lists_the_saved_workspaces_with_size_date_and_tables()
    {
        var (vm, store, _) = Create(
            new SavedWorkspaceInfo("monthly", 3 * MiB, ["orders", "stats.daily"], When),
            new SavedWorkspaceInfo("wide", 1024, ["a", "b", "c", "d", "e", "f", "g"], When),
            new SavedWorkspaceInfo("junk", 10, [], When, "Not a DuckDB database file."));

        await vm.LoadAsync();

        Assert.Equal(["junk", "monthly", "wide"], vm.Items.Select(i => i.Name));
        var monthly = vm.Items[1];
        Assert.Equal("3 MiB", monthly.SizeText);
        Assert.Equal(When.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), monthly.ModifiedText);
        Assert.Equal("2 tables: orders, stats.daily", monthly.TablesText);
        Assert.Equal("7 tables: a, b, c, d, e, ...", vm.Items[2].TablesText);
        Assert.True(vm.Items[0].HasProblem);
        Assert.Equal("Not a DuckDB database file.", vm.Items[0].TablesText);
        Assert.Equal("3 MiB in 3 saved workspaces.", vm.Summary);
        Assert.Equal(store.Directory, vm.Folder);
        Assert.Contains("agents cannot delete or rename", T.Get("Workspace.SavedExplanation"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_list_says_so()
    {
        var (vm, _, _) = Create();

        await vm.LoadAsync();

        Assert.Empty(vm.Items);
        Assert.Equal("No saved workspaces.", vm.Summary);
        Assert.False(vm.DeleteCommand.CanExecute(null));
        Assert.False(vm.RenameCommand.CanExecute(null));
    }

    [Fact]
    public async Task Delete_asks_first_and_only_deletes_on_yes()
    {
        var (vm, store, confirm) = Create(new SavedWorkspaceInfo("monthly", MiB, ["t"], When), new SavedWorkspaceInfo("other", MiB, ["t"], When));
        await vm.LoadAsync();
        vm.Selected = vm.Items[0];
        Assert.True(vm.DeleteCommand.CanExecute(null));

        confirm.Answer = false;
        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.Equal(2, (await store.ListAsync(TestContext.Current.CancellationToken)).Count);
        var (title, message) = Assert.Single(confirm.Questions);
        Assert.Equal("Delete saved workspace", title);
        Assert.Contains("'monthly' (1 MiB)", message, StringComparison.Ordinal);
        Assert.Contains("cannot be undone", message, StringComparison.Ordinal);

        confirm.Answer = true;
        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.Equal(["other"], vm.Items.Select(i => i.Name));
        Assert.Equal("Deleted 'monthly'.", vm.InfoMessage);
        Assert.Null(vm.Selected);
    }

    [Fact]
    public async Task Rename_uses_the_new_name_and_keeps_the_selection()
    {
        var (vm, _, _) = Create(new SavedWorkspaceInfo("monthly", MiB, ["t"], When), new SavedWorkspaceInfo("other", MiB, ["t"], When));
        await vm.LoadAsync();
        vm.Selected = vm.Items[0];
        Assert.Equal("monthly", vm.NewName);
        Assert.False(vm.RenameCommand.CanExecute(null));

        vm.NewName = "monthly-2026";
        Assert.True(vm.RenameCommand.CanExecute(null));
        await vm.RenameCommand.ExecuteAsync(null);

        Assert.Equal(["monthly-2026", "other"], vm.Items.Select(i => i.Name));
        Assert.Equal("monthly-2026", vm.Selected?.Name);
        Assert.Equal("Renamed 'monthly' to 'monthly-2026'.", vm.InfoMessage);
        Assert.Null(vm.ErrorMessage);
    }

    [Theory]
    [InlineData("bad name", "not a valid name")]
    [InlineData("OTHER", "already exists")]
    public async Task A_bad_or_taken_name_is_shown_and_nothing_changes(string newName, string expected)
    {
        var (vm, _, _) = Create(new SavedWorkspaceInfo("monthly", MiB, ["t"], When), new SavedWorkspaceInfo("other", MiB, ["t"], When));
        await vm.LoadAsync();
        vm.Selected = vm.Items[0];

        vm.NewName = newName;
        await vm.RenameCommand.ExecuteAsync(null);

        Assert.Contains(expected, vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(["monthly", "other"], vm.Items.Select(i => i.Name));
    }

    [Fact]
    public async Task A_failing_store_is_reported()
    {
        var (vm, store, _) = Create();
        store.OnList = _ => throw new LocalMcpException(ErrorCode.Internal, "disk on fire");

        await vm.LoadAsync();

        Assert.Contains("disk on fire", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("Unknown", vm.Summary);
    }

    [Fact]
    public async Task The_page_built_from_the_composition_lists_the_real_store()
    {
        var paths = AppPaths.ForTemp();
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(paths);
            services.AddSingleton(new WorkspaceSettingsRules(16L * 1024 * MiB, 8));
            services.AddSingleton<IPauseState>(new LocalMcp.Core.Runtime.PauseState());
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ISqlPreparer, LocalMcp.Core.Sql.SqlPreparer>();
            services.AddServiceModules(typeof(WorkspaceSettingsRules).Assembly);
            new WorkspaceFeature().ConfigureServices(services);
            await using var provider = services.BuildServiceProvider();

            Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "workspaces-saved"));
            await File.WriteAllTextAsync(Path.Combine(paths.DataDirectory, "workspaces-saved", "dropped.duckdb"), "x", TestContext.Current.CancellationToken);

            var vm = WorkspaceFeature.CreateViewModel(provider);
            await vm.LoadAsync();

            Assert.NotNull(vm.Saved);
            Assert.Equal(["dropped"], vm.Saved.Items.Select(i => i.Name));
            Assert.True(vm.Saved.Items[0].HasProblem);
            Assert.Equal(Path.Combine(paths.DataDirectory, "workspaces-saved"), vm.Saved.Folder);
        }
        finally
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(paths.DataDirectory)!, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
