using LocalMcp.App.Features.Sharing;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Sharing;

/// <summary>WP 12E: the "Create a portable copy" dialog and its place on the Sharing page.</summary>
public sealed class PortableCopyViewModelTests
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakePortableCopyExporter _exporter = new();
    private readonly FakeSharingDialogs _dialogs = new();
    private readonly InMemorySavedWorkspaces _saved = new(
        new SavedWorkspaceInfo("sales_2026", 2 * 1024 * 1024, ["orders", "customers"], Saved),
        new SavedWorkspaceInfo("one", 4096, ["t"], Saved),
        new SavedWorkspaceInfo("broken", 10, [], Saved, "Not a DuckDB database file."));

    private readonly InMemoryScriptLibrary _scripts = new(new SavedScript { Name = "monthly_report", Source = "output(1)", Description = "Totals per month.\nSecond line." });
    private readonly InMemoryProfileStore _profiles = new(TestProfiles.Sqlite("crm"));
    private readonly InMemoryApiSourceStore _apis = new(new ApiSource { Name = "crm-api", Kind = ApiKind.Rest, BaseUrl = "https://api.example.test/v1", Description = "Customers." });
    private readonly InMemorySharedFolders _folders = new(
        new SharedFolder { Name = "docs", Path = @"C:\Users\me\Documents\docs", Access = FolderAccess.ReadWrite },
        new SharedFolder { Name = "reports", Path = @"D:\reports" });

    private readonly FakePythonRuntime _python = new() { Status = new PythonRuntimeStatus(PythonRuntimeState.Ready, "0.13.14", "3.14.10", 300 * 1024 * 1024) };

    private PortableCopyViewModel Dialog(IPortableCopyExporter? exporter = null, IProjectStore? project = null) =>
        new(exporter ?? _exporter, _saved, _scripts, _profiles, _dialogs, _apis, _folders, _python, project);

    [Fact]
    public async Task The_dialog_lists_what_can_go_in_with_nothing_ticked()
    {
        using var culture = new CultureScope("en-US");
        var vm = Dialog();

        await vm.LoadAsync();

        Assert.Equal(["crm"], vm.Profiles.Select(p => p.Name));
        Assert.StartsWith("SQLite", vm.Profiles[0].Detail, StringComparison.Ordinal);
        Assert.Equal(["crm-api"], vm.Apis.Select(a => a.Name));
        Assert.Contains("https://api.example.test/v1", vm.Apis[0].Detail, StringComparison.Ordinal);
        Assert.Equal(["monthly_report"], vm.Scripts.Select(s => s.Name));
        Assert.Equal("Totals per month. ...", vm.Scripts[0].Detail);
        Assert.Equal(["one", "sales_2026"], vm.SavedWorkspaces.Select(w => w.Name).Order());
        Assert.Equal("2 tables, 2 MiB", vm.SavedWorkspaces.Single(w => w.Name == "sales_2026").Detail);
        Assert.Equal("1 table, 4 KiB", vm.SavedWorkspaces.Single(w => w.Name == "one").Detail);
        Assert.Equal(["docs", "reports"], vm.Folders.Select(f => f.Name));
        Assert.EndsWith(@" - C:\Users\me\Documents\docs", vm.Folders[0].Detail, StringComparison.Ordinal);
        Assert.NotEqual(vm.Folders[0].Detail![..8], vm.Folders[1].Detail![..8]);
        Assert.All(vm.Profiles.Concat(vm.Apis).Concat(vm.Scripts).Concat(vm.SavedWorkspaces).Concat(vm.Folders), item => Assert.False(item.IsSelected));

        Assert.True(vm.NeedsReview);
        Assert.False(vm.ReadyToUse);
        Assert.True(vm.IncludeApiHeaders);
        Assert.False(vm.IncludeUsernames);
        Assert.True(vm.ShowsPython);
        Assert.False(vm.IncludePythonRuntime);
        Assert.Equal("uv 0.13.14, Python 3.14.10", vm.PythonDetail);
        Assert.Equal("Now 300 MiB on this computer.", vm.PythonPackagesDetail);
        Assert.Equal("Project", vm.ProjectName);
        Assert.Null(vm.NameProblem);
        Assert.Null(vm.ErrorMessage);
        Assert.True(vm.CreateCommand.CanExecute(null));
        Assert.False(vm.CancelCommand.CanExecute(null));

        // The size of the program and an empty project is shown at once.
        var estimated = Assert.Single(_exporter.Estimated);
        Assert.Empty(estimated.Profiles);
        Assert.Equal("About 110 bytes before compression: program 100 bytes, project 10 bytes, shared folders 0 bytes, Python 0 bytes.", vm.SizeText);
    }

    [Fact]
    public async Task Every_change_of_a_tick_asks_for_the_size_again()
    {
        using var culture = new CultureScope("en-US");
        var vm = Dialog();
        await vm.LoadAsync();

        _exporter.Estimate = new PortableCopyEstimate(100L * 1024 * 1024, 2048, 5L * 1024 * 1024 * 1024 / 2, 0);
        vm.Folders[0].IsSelected = true;
        await vm.EstimateTask;

        Assert.Equal(["docs"], _exporter.Estimated[^1].SharedFolders);
        Assert.Equal("About 2.6 GiB before compression: program 100 MiB, project 2 KiB, shared folders 2.5 GiB, Python 0 bytes.", vm.SizeText);

        vm.SavedWorkspaces.Single(w => w.Name == "one").IsSelected = true;
        vm.IncludePythonRuntime = true;
        vm.IncludePythonPackages = true;
        vm.ReadyToUse = true;
        await vm.EstimateTask;

        var last = _exporter.Estimated[^1];
        Assert.Equal(["one"], last.SavedWorkspaces);
        Assert.True(last.IncludePythonRuntime);
        Assert.True(last.IncludePythonPackages);
        Assert.Equal(PortableStartState.ReadyToUse, last.StartState);
        Assert.Equal(6, _exporter.Estimated.Count);
    }

    [Fact]
    public async Task Packages_go_only_with_the_runtime()
    {
        var vm = Dialog();
        await vm.LoadAsync();
        vm.IncludePythonRuntime = true;
        vm.IncludePythonPackages = true;

        vm.IncludePythonRuntime = false;

        Assert.False(vm.IncludePythonPackages);
        await vm.EstimateTask;
        Assert.False(_exporter.Estimated[^1].IncludePythonPackages);
    }

    [Theory]
    [InlineData(PythonRuntimeState.NotInstalled)]
    [InlineData(PythonRuntimeState.Failed)]
    public async Task Python_that_is_not_installed_is_not_offered(PythonRuntimeState state)
    {
        _python.Status = new PythonRuntimeStatus(state, string.Empty, string.Empty, null);
        var vm = Dialog();
        vm.IncludePythonRuntime = true;

        await vm.LoadAsync();

        Assert.False(vm.ShowsPython);
        Assert.Null(vm.PythonDetail);
        Assert.False(vm.IncludePythonRuntime);
        Assert.False(_exporter.Estimated[^1].IncludePythonRuntime);
    }

    [Fact]
    public async Task Without_the_optional_stores_the_dialog_offers_less()
    {
        var vm = new PortableCopyViewModel(_exporter, _saved, _scripts, _profiles, _dialogs);

        await vm.LoadAsync();

        Assert.False(vm.ShowsApis);
        Assert.False(vm.ShowsFolders);
        Assert.False(vm.ShowsPython);
        Assert.Empty(vm.Apis);
        Assert.Empty(vm.Folders);
    }

    [Fact]
    public async Task Create_saves_what_is_ticked_where_the_user_chooses()
    {
        using var culture = new CultureScope("en-US");
        var vm = Dialog();
        await vm.LoadAsync();
        vm.ProjectName = "  Sales: 2026  ";
        vm.Profiles[0].IsSelected = true;
        vm.IncludeUsernames = true;
        vm.Apis[0].IsSelected = true;
        vm.IncludeApiHeaders = false;
        vm.Scripts[0].IsSelected = true;
        vm.SavedWorkspaces.Single(w => w.Name == "sales_2026").IsSelected = true;
        vm.Folders[1].IsSelected = true;
        vm.IncludePythonRuntime = true;

        // A cancelled file picker saves nothing.
        _dialogs.PortablePath = null;
        await vm.CreateCommand.ExecuteAsync(null);
        Assert.Empty(_exporter.Exports);
        Assert.Equal("Sales_ 2026.zip", _dialogs.PortableSuggestedName);
        Assert.Null(vm.InfoMessage);

        _dialogs.PortablePath = @"E:\copies\sales.zip";
        await vm.CreateCommand.ExecuteAsync(null);

        var (request, path, overwrite) = Assert.Single(_exporter.Exports);
        Assert.Equal(@"E:\copies\sales.zip", path);
        Assert.True(overwrite, "The save dialog already asked.");
        Assert.Equal("Sales: 2026", request.ProjectName);
        Assert.Equal(PortableStartState.NeedsReview, request.StartState);
        Assert.Equal(["crm"], request.Profiles);
        Assert.True(request.IncludeUsernames);
        Assert.Equal(["crm-api"], request.Apis);
        Assert.False(request.IncludeApiHeaders);
        Assert.Equal(["monthly_report"], request.Scripts);
        Assert.Equal(["sales_2026"], request.SavedWorkspaces);
        Assert.Equal(["reports"], request.SharedFolders);
        Assert.True(request.IncludePythonRuntime);
        Assert.False(request.IncludePythonPackages);
        Assert.Equal("Saved sales.zip (1000 bytes): 1 profiles, 1 APIs, 1 scripts, 1 saved workspaces, 1 shared folders, and Python.", vm.InfoMessage);
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.IsBusy);
        Assert.True(vm.CanEdit);
    }

    [Fact]
    public async Task A_copy_that_is_ready_to_use_is_asked_for_only_when_chosen()
    {
        using var culture = new CultureScope("en-US");
        var vm = Dialog();
        await vm.LoadAsync();
        _dialogs.PortablePath = @"E:\copy.zip";

        vm.ReadyToUse = true;
        Assert.False(vm.NeedsReview);
        await vm.CreateCommand.ExecuteAsync(null);
        vm.NeedsReview = true;
        Assert.False(vm.ReadyToUse);
        await vm.CreateCommand.ExecuteAsync(null);

        Assert.Equal([PortableStartState.ReadyToUse, PortableStartState.NeedsReview], _exporter.Exports.Select(e => e.Request.StartState));
        Assert.Equal("Saved copy.zip (1000 bytes): 0 profiles, 0 APIs, 0 scripts, 0 saved workspaces, 0 shared folders.", vm.InfoMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("tab\there")]
    public async Task A_name_that_cannot_be_a_projects_name_stops_the_copy(string name)
    {
        using var culture = new CultureScope("en-US");
        var vm = Dialog();
        await vm.LoadAsync();

        vm.ProjectName = name;

        Assert.Equal("Give the project a name of 1-100 characters.", vm.NameProblem);
        Assert.False(vm.CreateCommand.CanExecute(null));

        vm.ProjectName = new string('a', 100);
        Assert.Null(vm.NameProblem);
        Assert.True(vm.CreateCommand.CanExecute(null));
        vm.ProjectName = new string('a', 101);
        Assert.False(vm.CreateCommand.CanExecute(null));
    }

    [Fact]
    public void The_name_is_this_projects_in_a_portable_copy()
    {
        using var culture = new CultureScope("fi-FI");

        Assert.Equal("Asiakasprojekti", Dialog(project: FakeProjectStore.Named("Asiakasprojekti")).ProjectName);
        Assert.Equal("Projekti", Dialog(project: new FakeProjectStore()).ProjectName);
        Assert.Equal("Projekti", Dialog().ProjectName);
    }

    [Theory]
    [InlineData("Sales 2026", "Sales 2026")]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("ends with dots...", "ends with dots")]
    [InlineData("...", "project")]
    public void The_suggested_file_name_is_one_windows_allows(string project, string expected)
    {
        using var culture = new CultureScope("en-US");

        Assert.Equal(expected, PortableCopyViewModel.FileName(project));
    }

    [Fact]
    public async Task A_refusal_is_shown_in_the_ui_language()
    {
        using var culture = new CultureScope("fi-FI");
        var vm = Dialog();
        await vm.LoadAsync();
        _dialogs.PortablePath = @"E:\copy.zip";
        _exporter.OnExport = (_, _, _) => throw CoreText.Error(ErrorCode.Usage, "Portable.PythonNotInstalled");

        await vm.CreateCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.Equal(CoreText.ForUser(CoreText.Message("Portable.PythonNotInstalled")), vm.ErrorMessage);
        Assert.DoesNotContain("Python is not installed", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(vm.InfoMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_size_that_cannot_be_worked_out_says_why_and_does_not_stop_the_copy()
    {
        using var culture = new CultureScope("en-US");
        var exporter = new FailingEstimateExporter();
        var vm = Dialog(exporter);

        await vm.LoadAsync();

        Assert.Equal("The size is not known: The shared folder 'docs' is missing.", vm.SizeText);
        Assert.True(vm.CreateCommand.CanExecute(null));
    }

    [Fact]
    public async Task While_the_copy_is_written_the_dialog_shows_progress_and_can_cancel()
    {
        using var culture = new CultureScope("en-US");
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var exporter = new SlowPortableCopyExporter();
            var vm = Dialog(exporter);
            await vm.LoadAsync();
            _dialogs.PortablePath = @"E:\copy.zip";

            var writing = vm.CreateCommand.ExecuteAsync(null);

            Assert.True(vm.IsBusy);
            Assert.False(vm.CanEdit);
            Assert.False(vm.CreateCommand.CanExecute(null));
            Assert.True(vm.CancelCommand.CanExecute(null));
            Assert.Equal("Preparing...", vm.ProgressText);
            Assert.False(vm.ProgressUnknown);
            Assert.Equal(0, vm.ProgressPercent);

            exporter.Progress!.Report(500);
            Assert.Equal(25, vm.ProgressPercent);
            Assert.Equal("500 bytes of 1 KiB", vm.ProgressText);
            exporter.Progress.Report(5000);
            Assert.Equal(100, vm.ProgressPercent);

            vm.CancelCommand.Execute(null);
            await writing;

            Assert.True(exporter.Token.IsCancellationRequested);
            Assert.Equal("Cancelled. Nothing was saved.", vm.InfoMessage);
            Assert.Null(vm.ErrorMessage);
            Assert.False(vm.IsBusy);
            Assert.Null(vm.ProgressText);
            Assert.True(vm.CreateCommand.CanExecute(null));
            Assert.False(vm.CancelCommand.CanExecute(null));

            // Progress that arrives after the end changes nothing.
            exporter.Progress.Report(100);
            Assert.Null(vm.ProgressText);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    [Fact]
    public async Task Closing_the_dialog_cancels_a_copy_that_is_being_written()
    {
        using var culture = new CultureScope("en-US");
        var exporter = new SlowPortableCopyExporter();
        var vm = Dialog(exporter);
        await vm.LoadAsync();
        _dialogs.PortablePath = @"E:\copy.zip";
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;

        var writing = vm.CreateCommand.ExecuteAsync(null);
        vm.CloseCommand.Execute(null);
        await writing;

        Assert.Equal(1, closed);
        Assert.True(exporter.Token.IsCancellationRequested);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task A_finished_copy_is_reported_with_its_size()
    {
        using var culture = new CultureScope("fi-FI");
        var exporter = new SlowPortableCopyExporter { Estimate = new PortableCopyEstimate(0, 0, 0, 0) };
        var vm = Dialog(exporter);
        await vm.LoadAsync();
        _dialogs.PortablePath = @"E:\kopiot\projekti.zip";

        var writing = vm.CreateCommand.ExecuteAsync(null);
        Assert.True(vm.ProgressUnknown, "Without a size the bar cannot say how far the writing is.");
        exporter.Finish(@"E:\kopiot\projekti.zip");
        await writing;

        Assert.StartsWith("Tallennettu projekti.zip (2 KiB): 0 profiilia", vm.InfoMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ticks_survive_a_reload()
    {
        var vm = Dialog();
        await vm.LoadAsync();
        vm.Folders[0].IsSelected = true;
        await _folders.SaveAsync(new SharedFolder { Name = "new", Path = @"C:\new" }, TestContext.Current.CancellationToken);

        await vm.LoadAsync();

        Assert.Equal(["docs", "new", "reports"], vm.Folders.Select(f => f.Name));
        Assert.Equal(["docs"], vm.Folders.Where(f => f.IsSelected).Select(f => f.Name));
    }

    [Fact]
    public async Task The_page_opens_the_dialog_loaded()
    {
        using var culture = new CultureScope("en-US");
        var created = 0;
        var launcher = new PortableCopyLauncher(
            _exporter,
            () =>
            {
                created++;
                return Dialog();
            },
            _dialogs);

        Assert.True(launcher.IsAvailable);
        Assert.Null(launcher.UnavailableReason);
        launcher.OpenCommand.Execute(null);

        var dialog = Assert.Single(_dialogs.Shown);
        Assert.Equal(1, created);
        await dialog.EstimateTask;
        Assert.Equal(["crm"], dialog.Profiles.Select(p => p.Name));

        // Each opening is a new dialog: nothing is remembered from the last copy.
        launcher.OpenCommand.Execute(null);
        Assert.Equal(2, _dialogs.Shown.Count);
        Assert.NotSame(dialog, _dialogs.Shown[1]);
    }

    [Fact]
    public void A_development_build_shows_the_reason_instead_of_the_button()
    {
        using var culture = new CultureScope("fi-FI");
        _exporter.UnavailableReason = CoreText.Message("Portable.DevelopmentBuild");
        var launcher = new PortableCopyLauncher(_exporter, () => Dialog(), _dialogs);

        Assert.False(launcher.IsAvailable);
        Assert.StartsWith("Siirrettävän kopion", launcher.UnavailableReason, StringComparison.Ordinal);

        launcher.OpenCommand.Execute(null);
        Assert.Empty(_dialogs.Shown);
    }

    private sealed class FailingEstimateExporter : IPortableCopyExporter
    {
        public string? UnavailableReason => null;

        public Task<PortableCopyEstimate> EstimateAsync(PortableCopyRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<PortableCopyEstimate>(new LocalMcpException(ErrorCode.Usage, "The shared folder 'docs' is missing."));

        public Task<PortableCopyResult> ExportAsync(PortableCopyRequest request, string zipPath, bool overwrite, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PortableCopyResult(zipPath, 1));
    }
}
