using LocalMcp.App.Features.Sharing;
using LocalMcp.Core.Contracts;
using LocalMcp.Testing;

namespace LocalMcp.App.Tests.Features.Sharing;

public sealed class SharingViewModelTests
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakePackages _packages = new(Preview());
    private readonly FakeSharingDialogs _dialogs = new();
    private readonly InMemorySavedWorkspaces _saved = new(
        new SavedWorkspaceInfo("sales_2026", 2 * 1024 * 1024, ["orders", "customers"], Saved),
        new SavedWorkspaceInfo("broken", 10, [], Saved, "Not a DuckDB database file."));

    private readonly InMemoryScriptLibrary _scripts = new(new SavedScript { Name = "monthly_report", Source = "output(1)", Description = "Totals per month." });
    private readonly InMemoryProfileStore _profiles = new(TestProfiles.Sqlite("crm"));
    private readonly InMemoryApiSourceStore _apis = new(
        new ApiSource { Name = "crm-api", Kind = ApiKind.Rest, BaseUrl = "https://api.example.test/v1", Description = "Customers.\nMore lines." },
        new ApiSource { Name = "graph", Kind = ApiKind.GraphQl, BaseUrl = "https://api.example.test/graphql" });

    private ExportPackageViewModel Export() => new(_packages, _saved, _scripts, _profiles, _dialogs, _apis);

    private ImportPackageViewModel Import() => new(_packages, _saved, _scripts, _profiles, _dialogs, _apis);

    internal static PackagePreview Preview(bool withWorkspace = true, IReadOnlyList<PackageApiPreview>? apis = null) => new()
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
        Apis = apis ?? [],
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
        Assert.Equal("Saved sales.lmcp (1 KiB): 1 tables, 0 scripts, 1 profiles, 0 APIs.", vm.InfoMessage);
        Assert.Empty(request.Apis);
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
        Assert.Empty(request.Apis);
        Assert.Equal("Imported. Saved workspace: sales_2026_2; 1 scripts; 1 profiles; 0 APIs. 1 imported script waits for review on the Scripts page.", vm.InfoMessage);
        Assert.Equal(1, imported);
    }

    [Theory]
    [InlineData(true, true, "en-US", "Imported. Saved workspace: none; 2 scripts; 0 profiles; 0 APIs. 2 imported scripts wait for review on the Scripts page.")]
    [InlineData(false, false, "en-US", "Imported. Saved workspace: none; 0 scripts; 1 profiles; 0 APIs.")]
    [InlineData(true, true, "fi-FI", "Tuotu. Tallennettu työtila: ei mitään; 2 skriptiä; 0 profiilia; 0 rajapintaa. 2 tuotua skriptiä odottaa tarkistusta Skriptit-sivulla.")]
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

    // ---- API templates (PLAN 7i) ----

    [Fact]
    public async Task Export_lists_api_sources_with_headers_included_by_default()
    {
        using var culture = new CultureScope("en-US");
        var vm = Export();
        await vm.LoadAsync();

        Assert.True(vm.ShowsApis);
        Assert.Equal(["crm-api", "graph"], vm.Apis.Select(a => a.Name));
        Assert.Equal("REST, https://api.example.test/v1 - Customers. ...", vm.Apis[0].Detail);
        Assert.Equal("GraphQL, https://api.example.test/graphql", vm.Apis[1].Detail);
        Assert.True(vm.IncludeApiHeaders);
        Assert.False(vm.ExportCommand.CanExecute(null));

        vm.Apis[0].IsSelected = true;
        Assert.True(vm.ExportCommand.CanExecute(null));

        _dialogs.SavePath = @"C:\Users\me\Documents\apis.lmcp";
        await vm.ExportCommand.ExecuteAsync(null);

        var (request, _) = Assert.Single(_packages.Exports);
        Assert.Equal(["crm-api"], request.Apis);
        Assert.True(request.IncludeApiHeaders);
        Assert.Null(request.SavedWorkspace);
        Assert.Equal("Saved apis.lmcp (1 KiB): 0 tables, 0 scripts, 0 profiles, 1 APIs.", vm.InfoMessage);
        Assert.Equal("project.lmcp", _dialogs.SuggestedName);
    }

    [Fact]
    public async Task Unticking_default_headers_leaves_them_out_of_the_request()
    {
        using var culture = new CultureScope("en-US");
        var vm = Export();
        await vm.LoadAsync();
        foreach (var api in vm.Apis)
        {
            api.IsSelected = true;
        }

        vm.IncludeApiHeaders = false;
        _dialogs.SavePath = @"C:\out\apis.lmcp";
        await vm.ExportCommand.ExecuteAsync(null);

        var (request, _) = Assert.Single(_packages.Exports);
        Assert.Equal(["crm-api", "graph"], request.Apis);
        Assert.False(request.IncludeApiHeaders);

        // A reload keeps what was ticked.
        await vm.LoadAsync();
        Assert.All(vm.Apis, a => Assert.True(a.IsSelected));
    }

    [Fact]
    public async Task Without_an_api_store_the_export_offers_no_apis()
    {
        var vm = new ExportPackageViewModel(_packages, _saved, _scripts, _profiles, _dialogs);
        await vm.LoadAsync();

        Assert.False(vm.ShowsApis);
        Assert.Empty(vm.Apis);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task The_preview_shows_apis_with_base_url_authentication_and_headers_and_suggests_free_names()
    {
        using var culture = new CultureScope("en-US");
        var vm = Import();
        _packages.NextPreview = Preview(
            withWorkspace: false,
            apis:
            [
                new PackageApiPreview(SharingApis.Rest("crm-api", ("X-Tenant", "acme-4711"), ("Accept-Version", "2")), true),
                new PackageApiPreview(SharingApis.GraphQl("crm"), true),
                new PackageApiPreview(SharingApis.GraphQl("fresh"), false),
            ]);
        _dialogs.OpenPath = @"C:\in\apis.lmcp";

        await vm.OpenCommand.ExecuteAsync(null);

        Assert.Equal(["crm-api", "crm", "fresh"], vm.Apis.Select(a => a.Name));
        Assert.Equal(
            "REST, https://api.example.test/v1, authentication: Bearer token" + Environment.NewLine + "Default headers: X-Tenant: acme-4711; Accept-Version: 2",
            vm.Apis[0].Detail);
        Assert.Equal(
            "GraphQL, https://api.example.test/graphql, authentication: API key in a header" + Environment.NewLine + "No default headers",
            vm.Apis[1].Detail);
        Assert.Equal("Something here already has this name: choose another.", vm.Apis[0].TakenNote);
        Assert.Null(vm.Apis[2].TakenNote);

        // crm-api is an API here; crm is a profile here and the package's profile crm already took crm_2.
        Assert.Equal("crm_2", vm.Profiles[0].NewName);
        Assert.Equal(["crm-api_2", "crm_3", "fresh"], vm.Apis.Select(a => a.NewName));
        Assert.True(vm.ImportCommand.CanExecute(null));
    }

    [Fact]
    public async Task Profiles_and_apis_share_names_in_the_import_form()
    {
        using var culture = new CultureScope("en-US");
        var vm = Import();
        _packages.NextPreview = Preview(withWorkspace: false, apis: [new PackageApiPreview(SharingApis.GraphQl("fresh"), false)]);
        _dialogs.OpenPath = @"C:\in\apis.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);

        vm.Apis[0].NewName = "graph";
        Assert.Equal("This name is already in use here.", vm.Apis[0].Problem);

        vm.Apis[0].NewName = "crm"; // a profile here
        Assert.Equal("This name is already in use here.", vm.Apis[0].Problem);

        vm.Profiles[0].NewName = "graph"; // an API here
        Assert.Equal("This name is already in use here.", vm.Profiles[0].Problem);

        vm.Profiles[0].NewName = "shared";
        vm.Apis[0].NewName = "SHARED";
        Assert.Equal("The same name is chosen twice.", vm.Apis[0].Problem);
        Assert.False(vm.ImportCommand.CanExecute(null));

        vm.Apis[0].NewName = "bad name";
        Assert.Equal("Use 1-64 letters, digits, dots, underscores or hyphens.", vm.Apis[0].Problem);

        vm.Apis[0].NewName = "monthly_report"; // a script's name is fine for an API
        Assert.Null(vm.Apis[0].Problem);
        Assert.True(vm.ImportCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("en-US", "Imported. Saved workspace: none; 0 scripts; 0 profiles; 2 APIs. Imported APIs are turned off for agents, with write mode Never: set their secret on the APIs page and turn them on there.")]
    [InlineData("fi-FI", "Tuotu. Tallennettu työtila: ei mitään; 0 skriptiä; 0 profiilia; 2 rajapintaa. Tuodut rajapinnat ovat pois päältä agenteilta, kirjoitustilana Ei koskaan: aseta niiden salaisuus Rajapinnat-sivulla ja ota ne siellä käyttöön.")]
    public async Task Import_sends_the_ticked_apis_with_their_new_names_and_says_they_need_a_secret(string culture, string expected)
    {
        using var scope = new CultureScope(culture);
        var vm = Import();
        var preview = Preview(
            withWorkspace: false,
            apis:
            [
                new PackageApiPreview(SharingApis.Rest("crm-api"), true),
                new PackageApiPreview(SharingApis.GraphQl("fresh"), false),
                new PackageApiPreview(SharingApis.GraphQl("skipped"), false),
            ]);
        _packages.NextPreview = preview;
        _dialogs.OpenPath = @"C:\in\apis.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);
        foreach (var row in vm.Scripts.Concat(vm.Profiles))
        {
            row.IsSelected = false;
        }

        vm.Apis[2].IsSelected = false;
        vm.Apis[1].NewName = " fresh_api ";
        await vm.ImportCommand.ExecuteAsync(null);

        var (id, request) = Assert.Single(_packages.Imports);
        Assert.Equal(preview.Id, id);
        Assert.Equal(new Dictionary<string, string> { ["crm-api"] = "crm-api_2", ["fresh"] = "fresh_api" }, request.Apis);
        Assert.Empty(request.Profiles);
        Assert.Empty(vm.Apis);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(expected, vm.InfoMessage);
    }

    [Fact]
    public async Task The_api_preview_speaks_finnish()
    {
        using var culture = new CultureScope("fi-FI");
        var vm = Import();
        _packages.NextPreview = Preview(withWorkspace: false, apis: [new PackageApiPreview(SharingApis.Rest("x", ("X-Tenant", "t1")), false), new PackageApiPreview(SharingApis.GraphQl("y"), false)]);
        _dialogs.OpenPath = @"C:\in\apis.lmcp";
        await vm.OpenCommand.ExecuteAsync(null);

        Assert.Equal("REST, https://api.example.test/v1, todennus: Bearer-tunnus (token)" + Environment.NewLine + "Jokaisen pyynnön otsakkeet: X-Tenant: t1", vm.Apis[0].Detail);
        Assert.EndsWith(Environment.NewLine + "Ei jokaisen pyynnön otsakkeita", vm.Apis[1].Detail, StringComparison.Ordinal);
    }
}
