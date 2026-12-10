using System.Globalization;
using LocalMcp.App.Features.Sharing;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Sharing;

public sealed class SharingViewModelTests
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakePackages _packages = new();
    private readonly FakeDialogs _dialogs = new();
    private readonly InMemorySavedWorkspaces _saved = new(
        new SavedWorkspaceInfo("sales_2026", 2 * 1024 * 1024, ["orders", "customers"], Saved),
        new SavedWorkspaceInfo("broken", 10, [], Saved, "Not a DuckDB database file."));

    private readonly InMemoryScriptLibrary _scripts = new(new SavedScript { Name = "monthly_report", Source = "output(1)", Description = "Totals per month." });
    private readonly InMemoryProfileStore _profiles = new(TestProfiles.Sqlite("crm"));

    private ExportPackageViewModel Export() => new(_packages, _saved, _scripts, _profiles, _dialogs);

    private ImportPackageViewModel Import() => new(_packages, _saved, _scripts, _profiles, _dialogs);

    private static PackagePreview Preview(bool withWorkspace = true) => new()
    {
        Id = Guid.NewGuid(),
        FileName = "sales.lmcp",
        Bytes = 4096,
        AppVersion = "1.4.0",
        CreatedAt = Saved,
        CreatedBy = "Niko",
        Note = "For the board.",
        WorkspaceName = withWorkspace ? "sales_2026" : null,
        WorkspaceNameTaken = withWorkspace,
        Tables = withWorkspace ? [new PackageTablePreview("orders", 1200, ["crm"], false), new PackageTablePreview("notes", 1, [], true)] : [],
        Scripts =
        [
            new PackageScriptPreview(new ScriptTemplate("monthly_report", "Totals.", "output(1)", []), true),
            new PackageScriptPreview(new ScriptTemplate("cleanup", "Cleans.", "output(2)", []), false),
        ],
        Profiles = [new PackageProfilePreview(new ProfileTemplate("crm", "CRM.", DatabaseKind.PostgreSql, "db.example.test", 5432, "crm", null, new Dictionary<string, string>()), true)],
    };

    [Fact]
    public async Task Export_lists_what_can_go_in_and_needs_something_ticked()
    {
        using var culture = new CultureScope("en-US");
        var vm = Export();

        await vm.LoadAsync();

        Assert.Equal([null, "sales_2026"], vm.Workspaces.Select(w => w.Name));
        Assert.Equal("(No tables)", vm.Workspaces[0].Label);
        Assert.Equal("sales_2026 (2 tables, 2 MiB)", vm.Workspaces[1].Label);
        Assert.Equal(["monthly_report"], vm.Scripts.Select(s => s.Name));
        Assert.Equal("Totals per month.", vm.Scripts[0].Detail);
        Assert.Equal(["crm"], vm.Profiles.Select(p => p.Name));
        Assert.StartsWith("SQLite", vm.Profiles[0].Detail, StringComparison.Ordinal);
        Assert.False(vm.ExportCommand.CanExecute(null));
        Assert.Null(vm.WorkspaceNotice);

        vm.Scripts[0].IsSelected = true;
        Assert.True(vm.ExportCommand.CanExecute(null));
        vm.Scripts[0].IsSelected = false;
        Assert.False(vm.ExportCommand.CanExecute(null));

        vm.SelectedWorkspace = vm.Workspaces[1];
        Assert.True(vm.ExportCommand.CanExecute(null));
        Assert.Contains("'sales_2026'", vm.WorkspaceNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_saves_where_the_user_chooses_and_reports_what_went_in()
    {
        using var culture = new CultureScope("en-US");
        var vm = Export();
        await vm.LoadAsync();
        vm.SelectedWorkspace = vm.Workspaces[1];
        vm.Profiles[0].IsSelected = true;
        vm.IncludeUsernames = true;
        vm.CreatedBy = "  Niko ";
        vm.Note = " For the board. ";

        _dialogs.SavePath = null;
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Empty(_packages.Exports);
        Assert.Equal("sales_2026.lmcp", _dialogs.SuggestedName);

        _dialogs.SavePath = @"C:\Users\me\Documents\sales.lmcp";
        await vm.ExportCommand.ExecuteAsync(null);

        var (request, path) = Assert.Single(_packages.Exports);
        Assert.Equal(@"C:\Users\me\Documents\sales.lmcp", path);
        Assert.Equal("sales_2026", request.SavedWorkspace);
        Assert.Empty(request.Scripts);
        Assert.Equal(["crm"], request.Profiles);
        Assert.True(request.IncludeUsernames);
        Assert.Equal(("Niko", "For the board."), (request.CreatedBy, request.Note));
        Assert.Equal("Saved sales.lmcp (1 KiB): 1 tables, 0 scripts, 1 profiles.", vm.InfoMessage);
        Assert.Null(vm.ErrorMessage);

        _packages.ExportError = new LocalMcpException(ErrorCode.Usage, "There is no profile named 'crm'.");
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Equal("There is no profile named 'crm'.", vm.ErrorMessage);
        Assert.Null(vm.InfoMessage);
    }

    [Fact]
    public async Task Opening_a_package_shows_its_contents_and_suggests_names_for_conflicts()
    {
        using var culture = new CultureScope("en-US");
        var vm = Import();
        _packages.NextPreview = Preview();
        await _saved.RenameAsync("broken", "sales_2026_2", TestContext.Current.CancellationToken);

        _dialogs.OpenPath = null;
        await vm.OpenCommand.ExecuteAsync(null);
        Assert.False(vm.HasPreview);

        _dialogs.OpenPath = @"C:\in\sales.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);

        Assert.True(vm.HasPreview);
        Assert.StartsWith("sales.lmcp, made by Niko on ", vm.PackageSummary, StringComparison.Ordinal);
        Assert.Equal("For the board.", vm.PackageNote);
        Assert.Equal(("sales_2026", "sales_2026_3"), (vm.Workspace!.Name, vm.Workspace.NewName));
        Assert.NotNull(vm.Workspace.TakenNote);
        Assert.Equal(["orders", "notes"], vm.Tables.Select(t => t.Name));
        Assert.Equal(("1,200 rows", "from crm"), (vm.Tables[0].RowsText, vm.Tables[0].SourcesText));
        Assert.Equal(("1 row", "origin unknown"), (vm.Tables[1].RowsText, vm.Tables[1].SourcesText));
        Assert.Equal(["monthly_report_2", "cleanup"], vm.Scripts.Select(s => s.NewName));
        Assert.Null(vm.Scripts[1].TakenNote);
        Assert.Equal("crm_2", vm.Profiles[0].NewName);
        Assert.Equal("PostgreSQL, db.example.test:5432, database crm", vm.Profiles[0].Detail);
        Assert.True(vm.ImportCommand.CanExecute(null));
    }

    [Fact]
    public async Task Names_in_use_invalid_or_chosen_twice_block_the_import_until_fixed_or_unticked()
    {
        using var culture = new CultureScope("en-US");
        var vm = Import();
        _packages.NextPreview = Preview();
        _dialogs.OpenPath = @"C:\in\sales.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);

        vm.Scripts[0].NewName = "monthly_report";
        Assert.Equal("This name is already in use here.", vm.Scripts[0].Problem);
        Assert.False(vm.ImportCommand.CanExecute(null));

        vm.Scripts[0].NewName = "Cleanup";
        Assert.Equal("The same name is chosen twice.", vm.Scripts[1].Problem);
        Assert.False(vm.ImportCommand.CanExecute(null));

        vm.Scripts[0].NewName = "bad name";
        Assert.NotNull(vm.Scripts[0].Problem);
        Assert.Null(vm.Scripts[1].Problem);

        vm.Workspace!.NewName = ".hidden";
        Assert.NotNull(vm.Workspace.Problem);

        vm.Scripts[0].IsSelected = false;
        vm.Workspace.IsSelected = false;
        Assert.Null(vm.Scripts[0].Problem);
        Assert.True(vm.ImportCommand.CanExecute(null));

        foreach (var row in vm.Scripts.Concat(vm.Profiles))
        {
            row.IsSelected = false;
        }

        Assert.False(vm.ImportCommand.CanExecute(null));
    }

    [Fact]
    public async Task Import_sends_only_what_is_ticked_with_the_new_names_and_closes_the_package()
    {
        using var culture = new CultureScope("en-US");
        var vm = Import();
        var preview = Preview();
        _packages.NextPreview = preview;
        _dialogs.OpenPath = @"C:\in\sales.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);
        var imported = 0;
        vm.Imported += (_, _) => imported++;

        vm.Scripts[1].IsSelected = false;
        vm.Profiles[0].NewName = " crm_board ";
        await vm.ImportCommand.ExecuteAsync(null);

        var (id, request) = Assert.Single(_packages.Imports);
        Assert.Equal(preview.Id, id);
        Assert.Equal("sales_2026_2", request.WorkspaceName);
        Assert.Equal(new Dictionary<string, string> { ["monthly_report"] = "monthly_report_2" }, request.Scripts);
        Assert.Equal(new Dictionary<string, string> { ["crm"] = "crm_board" }, request.Profiles);
        Assert.Equal([preview.Id], _packages.Closed);
        Assert.False(vm.HasPreview);
        Assert.Empty(vm.Scripts);
        Assert.Equal("Imported. Saved workspace: sales_2026_2; 1 scripts; 1 profiles. 1 imported script waits for review on the Scripts page.", vm.InfoMessage);
        Assert.Equal(1, imported);
    }

    [Theory]
    [InlineData(true, true, "en-US", "Imported. Saved workspace: none; 2 scripts; 0 profiles. 2 imported scripts wait for review on the Scripts page.")]
    [InlineData(false, false, "en-US", "Imported. Saved workspace: none; 0 scripts; 1 profiles.")]
    [InlineData(true, true, "fi-FI", "Tuotu. Tallennettu työtila: ei mitään; 2 skriptiä; 0 profiilia. 2 tuotua skriptiä odottaa tarkistusta Skriptit-sivulla.")]
    public async Task The_import_summary_says_how_many_scripts_wait_for_review(bool scripts, bool noProfiles, string culture, string expected)
    {
        using var scope = new CultureScope(culture);
        var vm = Import();
        _packages.NextPreview = Preview(withWorkspace: false);
        _dialogs.OpenPath = @"C:\in\sales.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);
        foreach (var row in vm.Scripts)
        {
            row.IsSelected = scripts;
        }

        vm.Profiles[0].IsSelected = !noProfiles;
        if (!noProfiles)
        {
            vm.Profiles[0].NewName = "crm_2";
        }

        await vm.ImportCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(expected, vm.InfoMessage);
    }

    [Fact]
    public async Task A_refused_package_shows_why_and_cancel_closes_an_open_one()
    {
        using var culture = new CultureScope("en-US");
        var vm = Import();
        _dialogs.OpenPath = @"C:\in\bad.lmcp";
        _packages.OpenError = new LocalMcpException(ErrorCode.Usage, "The package cannot be opened. The package has an entry that is a link.");

        await vm.OpenCommand.ExecuteAsync(null);

        Assert.Equal("The package cannot be opened. The package has an entry that is a link.", vm.ErrorMessage);
        Assert.False(vm.HasPreview);

        _packages.OpenError = null;
        _packages.NextPreview = Preview(withWorkspace: false);
        await vm.OpenCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.Workspace);
        Assert.Empty(vm.Tables);
        Assert.True(vm.CancelCommand.CanExecute(null));

        vm.CancelCommand.Execute(null);

        Assert.Equal([_packages.NextPreview.Id], _packages.Closed);
        Assert.False(vm.HasPreview);
        Assert.False(vm.CancelCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_page_speaks_finnish_under_a_finnish_ui_culture()
    {
        using (new CultureScope("fi-FI"))
        {
            var vm = Import();
            _packages.NextPreview = Preview();
            _dialogs.OpenPath = @"C:\in\sales.lmcp";
            await vm.OpenCommand.ExecuteAsync(null);

            Assert.Equal("1 rivi", vm.Tables[1].RowsText);
            Assert.Equal("lähde crm", vm.Tables[0].SourcesText);
            Assert.Equal("Täällä on jo jotain tällä nimellä: valitse toinen.", vm.Workspace!.TakenNote);
            Assert.Equal("Jakaminen", new SharingFeature().Title);
        }
    }

    /// <summary>Sets the UI culture and the formatting culture, and puts both back.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _ui = CultureInfo.CurrentUICulture;
        private readonly CultureInfo _format = CultureInfo.CurrentCulture;

        public CultureScope(string name)
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        }

        public void Dispose()
        {
            CultureInfo.CurrentUICulture = _ui;
            CultureInfo.CurrentCulture = _format;
        }
    }

    private sealed class FakeDialogs : ISharingDialogs
    {
        public string? SavePath { get; set; }

        public string? OpenPath { get; set; }

        public string? SuggestedName { get; private set; }

        public string? PickSaveFile(string suggestedName)
        {
            SuggestedName = suggestedName;
            return SavePath;
        }

        public string? PickOpenFile() => OpenPath;
    }

    private sealed class FakePackages : IProjectPackageService
    {
        public List<(PackageExportRequest Request, string Path)> Exports { get; } = [];

        public List<(Guid Id, PackageImportRequest Request)> Imports { get; } = [];

        public List<Guid> Closed { get; } = [];

        public PackagePreview NextPreview { get; set; } = Preview();

        public LocalMcpException? ExportError { get; set; }

        public LocalMcpException? OpenError { get; set; }

        public Task<PackageExportResult> ExportAsync(PackageExportRequest request, string path, CancellationToken cancellationToken = default)
        {
            if (ExportError is { } error)
            {
                throw error;
            }

            Exports.Add((request, path));
            return Task.FromResult(new PackageExportResult(path, 1024, request.SavedWorkspace is null ? 0 : 1, request.Scripts.Count, request.Profiles.Count));
        }

        public Task<PackagePreview> OpenAsync(string path, CancellationToken cancellationToken = default) =>
            OpenError is { } error ? throw error : Task.FromResult(NextPreview);

        public Task<PackageImportResult> ImportAsync(Guid packageId, PackageImportRequest request, CancellationToken cancellationToken = default)
        {
            Imports.Add((packageId, request));
            return Task.FromResult(new PackageImportResult(request.WorkspaceName, request.Scripts.Values.ToList(), request.Profiles.Values.ToList()));
        }

        public void Close(Guid packageId) => Closed.Add(packageId);
    }
}
