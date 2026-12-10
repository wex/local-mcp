using System.Globalization;
using System.IO;
using LocalMcp.App.Features.Workspace;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Features.Workspace;

public sealed class WorkspaceSettingsViewModelTests : IDisposable
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024 * MiB;

    private static readonly WorkspaceSettingsRules Rules = new(16 * GiB, 8);

    private readonly AppPaths _paths = AppPaths.ForTemp();
    private ServiceProvider? _provider;

    private string SettingsFile => Path.Combine(_paths.SettingsDirectory, "workspace-settings.json");

    public void Dispose()
    {
        _provider?.Dispose();
        try
        {
            Directory.Delete(Path.GetDirectoryName(_paths.DataDirectory)!, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was written.
        }
    }

    private static WorkspaceOptions Stored => new()
    {
        MemoryLimitBytes = 2 * GiB,
        Threads = 3,
        MaxBytesPerWorkspace = 20 * GiB,
        QueryLimits = new QueryLimits(800, 48 * 1024, TimeSpan.FromSeconds(20)),
        FileTimeout = TimeSpan.FromMinutes(15),
    };

    /// <summary>The real JSON store, as the app registers it.</summary>
    private IWorkspaceSettings RealStore()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_paths);
        services.AddSingleton(Rules);
        services.AddServiceModules(typeof(WorkspaceSettingsRules).Assembly);
        _provider = services.BuildServiceProvider();
        var store = _provider.GetRequiredService<IWorkspaceSettings>();
        Assert.IsAssignableFrom<IWorkspaceSettingsFile>(store);
        return store;
    }

    private static string N(long value) => value.ToString(CultureInfo.CurrentCulture);

    [Fact]
    public async Task Load_fills_the_form_from_the_stored_settings()
    {
        var vm = new WorkspaceSettingsViewModel(new InMemoryWorkspaceSettings(Stored), Rules, _paths);

        await vm.LoadAsync();

        Assert.Equal(N(2048), vm.MemoryLimitMiBText);
        Assert.Equal("= 2 GiB", vm.MemoryLimitDisplay);
        Assert.Equal(N(3), vm.ThreadsText);
        Assert.Equal(N(20 * 1024), vm.MaxSizeMiBText);
        Assert.Equal("= 20 GiB", vm.MaxSizeDisplay);
        Assert.Equal(N(800), vm.QueryMaxRowsText);
        Assert.Equal(N(48), vm.QueryMaxKiBText);
        Assert.Equal(N(20), vm.QueryTimeoutSecondsText);
        Assert.Equal(N(15), vm.FileTimeoutMinutesText);
        Assert.Null(vm.FileProblem);
        Assert.Null(vm.ErrorMessage);
        Assert.Contains("16 GiB", vm.MemoryLimitHint, StringComparison.Ordinal);
        Assert.Contains("1 to 8", vm.ThreadsHint, StringComparison.Ordinal);
        Assert.Contains("keep", T.Get("Workspace.OpenSessionsNote"), StringComparison.Ordinal);
        Assert.Equal("Empty (no workspaces).", vm.FolderUsage);
    }

    [Fact]
    public async Task Save_stores_the_form_and_says_open_sessions_keep_theirs()
    {
        var settings = new InMemoryWorkspaceSettings(Stored);
        var vm = new WorkspaceSettingsViewModel(settings, Rules, _paths);
        await vm.LoadAsync();

        vm.MemoryLimitMiBText = N(512);
        vm.ThreadsText = N(2);
        vm.MaxSizeMiBText = N(1024);
        vm.QueryMaxRowsText = N(100);
        vm.QueryMaxKiBText = N(16);
        vm.QueryTimeoutSecondsText = N(10);
        vm.FileTimeoutMinutesText = N(90);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Contains("open sessions keep theirs", vm.InfoMessage, StringComparison.Ordinal);
        Assert.Equal(
            new WorkspaceOptions
            {
                MemoryLimitBytes = 512 * MiB,
                Threads = 2,
                MaxBytesPerWorkspace = 1 * GiB,
                QueryLimits = new QueryLimits(100, 16 * 1024, TimeSpan.FromSeconds(10)),
                FileTimeout = TimeSpan.FromMinutes(90),
            },
            settings.Current);
    }

    [Fact]
    public async Task Text_that_is_not_a_positive_number_is_reported_and_nothing_is_saved()
    {
        var settings = new InMemoryWorkspaceSettings(Stored);
        var vm = new WorkspaceSettingsViewModel(settings, Rules, _paths);
        await vm.LoadAsync();

        vm.ThreadsText = "many";
        vm.QueryMaxRowsText = "0";
        vm.MemoryLimitMiBText = "-1";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("Threads must be a whole number", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Max rows must be a whole number", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Memory limit (MiB) must be a whole number", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(string.Empty, vm.MemoryLimitDisplay);
        Assert.Null(vm.InfoMessage);
        Assert.Equal(Stored, settings.Current);
    }

    [Fact]
    public async Task The_stores_validation_message_is_shown()
    {
        var vm = new WorkspaceSettingsViewModel(RealStore(), Rules, _paths);
        await vm.LoadAsync();

        vm.ThreadsText = N(9);
        vm.MemoryLimitMiBText = N(32);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("Threads must be between 1 and 8", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("memory limit must be between 64 MiB", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(vm.InfoMessage);
        Assert.False(File.Exists(SettingsFile));
    }

    [Fact]
    public async Task Reset_fills_in_the_defaults_without_saving()
    {
        var settings = new InMemoryWorkspaceSettings(Stored);
        var vm = new WorkspaceSettingsViewModel(settings, Rules, _paths);
        await vm.LoadAsync();

        vm.ResetToDefaultsCommand.Execute(null);

        var defaults = new WorkspaceOptions();
        Assert.Equal(N(1024), vm.MemoryLimitMiBText);
        Assert.Equal(N(defaults.Threads), vm.ThreadsText);
        Assert.Equal(N(10 * 1024), vm.MaxSizeMiBText);
        Assert.Equal(N(500), vm.QueryMaxRowsText);
        Assert.Equal(N(32), vm.QueryMaxKiBText);
        Assert.Equal(N(30), vm.QueryTimeoutSecondsText);
        Assert.Equal(N(60), vm.FileTimeoutMinutesText);
        Assert.Contains("Click Save", vm.InfoMessage, StringComparison.Ordinal);
        Assert.Equal(Stored, settings.Current);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal(defaults, settings.Current);
    }

    [Fact]
    public async Task An_unusable_settings_file_is_reported_and_left_alone()
    {
        Directory.CreateDirectory(_paths.SettingsDirectory);
        var file = SettingsFile;
        await File.WriteAllTextAsync(file, """{ "schemaVersion": 7 }""", TestContext.Current.CancellationToken);
        var vm = new WorkspaceSettingsViewModel(RealStore(), Rules, _paths);

        await vm.LoadAsync();

        Assert.NotNull(vm.FileProblem);
        Assert.Contains("newer version", vm.FileProblem, StringComparison.Ordinal);
        Assert.Equal(N(1024), vm.MemoryLimitMiBText);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Contains("left unchanged", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("""{ "schemaVersion": 7 }""", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));

        // Moved away by the user: saving works and the warning goes.
        File.Delete(file);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.FileProblem);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task The_workspaces_folder_size_is_shown()
    {
        var one = Path.Combine(_paths.WorkspacesDirectory, "a");
        var two = Path.Combine(_paths.WorkspacesDirectory, "b", "tmp");
        Directory.CreateDirectory(one);
        Directory.CreateDirectory(two);
        await File.WriteAllBytesAsync(Path.Combine(one, "workspace.duckdb"), new byte[2 * 1024 * 1024], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(two, "spill"), new byte[1024 * 1024], TestContext.Current.CancellationToken);
        var vm = new WorkspaceSettingsViewModel(new InMemoryWorkspaceSettings(), Rules, _paths);

        await vm.LoadAsync();

        Assert.Equal("3 MiB in 2 workspaces.", vm.FolderUsage);
        Assert.Equal(_paths.WorkspacesDirectory, vm.WorkspacesFolder);
    }

    [Fact]
    public async Task The_saved_workspaces_cap_is_in_the_form_and_validated_by_the_store()
    {
        var vm = new WorkspaceSettingsViewModel(RealStore(), Rules, _paths);
        await vm.LoadAsync();
        Assert.Equal(N(20 * 1024), vm.SavedMaxSizeMiBText);
        Assert.Equal("= 20 GiB", vm.SavedMaxSizeDisplay);
        Assert.Contains("100 MiB", WorkspaceSettingsViewModel.SavedMaxSizeHint, StringComparison.Ordinal);

        vm.SavedMaxSizeMiBText = N(50);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("saved workspaces must be at least 100 MiB", vm.ErrorMessage, StringComparison.Ordinal);

        vm.SavedMaxSizeMiBText = N(5 * 1024);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Contains("\"maxBytesSavedWorkspaces\": 5368709120", await File.ReadAllTextAsync(SettingsFile, TestContext.Current.CancellationToken), StringComparison.Ordinal);

        vm.SavedMaxSizeMiBText = "lots";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("Saved workspaces size cap (MiB) must be a whole number", vm.ErrorMessage, StringComparison.Ordinal);
    }
}
