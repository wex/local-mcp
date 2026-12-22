using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tests.Portable.Export;

/// <summary>WP 12E: what a portable copy holds, and the state it starts in.</summary>
public sealed class PortableCopyContentTests
{
    private static CancellationToken Ct => PortableCopyFixture.Ct;

    private static Profile Crm() => new()
    {
        Name = "crm",
        Description = "Customers and orders.",
        Kind = DatabaseKind.PostgreSql,
        ConnectionString = @"Host=db.example.test;Port=5433;Database=crm;Username=niko_user;SSL Mode=Require;Search Path=sales;Passfile=C:\private\pgpass.conf;SSL Certificate=C:\private\client.crt;Application Name=report;Timeout=40",
        WriteMode = WriteMode.Allow,
        QueryCeiling = new QueryLimits(77, 4096, TimeSpan.FromSeconds(12)),
        EnabledForAgents = true,
    };

    private static ApiSource CrmApi() => new()
    {
        Name = "crm-api",
        Description = "Customers.",
        Kind = ApiKind.Rest,
        BaseUrl = "https://api.example.test/v1",
        Auth = new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" },
        AllowedPaths = ["/customers"],
        DefaultHeaders = new Dictionary<string, string> { ["X-Tenant"] = "acme-4711" },
        WriteMode = WriteMode.Ask,
        RequestsPerMinute = 30,
        EnabledForAgents = true,
    };

    /// <summary>A copy of the app with two of everything, so a test can tick one and leave one.</summary>
    private static async Task<(PortableCopyFixture Source, Profile Crm, ApiSource Api)> SourceAsync()
    {
        var source = new PortableCopyFixture();
        var crm = Crm();
        await source.Profiles.SaveAsync(crm, Ct);
        await source.Profiles.SaveAsync(new Profile { Name = "shop", Kind = DatabaseKind.MySql, ConnectionString = "Server=mysql.example.test;Database=shop;User ID=shop_reader" }, Ct);
        var api = CrmApi();
        await source.Apis.SaveAsync(api, Ct);
        await source.Apis.SaveAsync(new ApiSource { Name = "other-api", Kind = ApiKind.GraphQl, BaseUrl = "https://other.example.test/graphql" }, Ct);
        await source.Scripts.SaveAsync(
            new SavedScript
            {
                Name = "monthly_report",
                Description = "Totals per month.",
                Source = "const c = open('crm'); output(c.query('select 1'));",
                Parameters = [new ScriptParameter("month", "YYYY-MM")],
                AllowWritesWithoutAsking = true,
                EnabledForAgents = true,
            },
            Ct);
        await source.Scripts.SaveAsync(
            new SavedScript
            {
                Name = "fetch_rates",
                Language = ScriptLanguage.Python,
                Source = "import localmcp\nlocalmcp.output(1)\n",
                RunWithoutAsking = true,
                EnabledForAgents = true,
            },
            Ct);
        await source.Scripts.SaveAsync(new SavedScript { Name = "left_behind", Source = "output(2)" }, Ct);
        await source.SaveWorkspaceAsync("sales_2026", new SourceProfile(crm.Id, crm.Name), rows: 7);
        await source.SaveWorkspaceAsync("scratch", new SourceProfile(crm.Id, crm.Name), rows: 2);
        await source.ShareAsync("docs", FolderAccess.ReadWrite, ("readme.txt", "hello"), (@"sub\deep\data.csv", "a,b\n1,2\n"));
        await source.ShareAsync("private", FolderAccess.ReadOnly, ("diary.txt", "not for others"));
        await source.Python.SaveAsync(new PythonSettings { Enabled = true, Timeout = TimeSpan.FromSeconds(90), AllowedPackages = ["requests"] }, Ct);
        await source.WorkspaceSettings.SaveAsync(source.WorkspaceSettings.Current with { QueryLimits = new QueryLimits(123, 16 * 1024, TimeSpan.FromSeconds(20)) }, Ct);
        return (source, crm, api);
    }

    private static PortableCopyRequest Ticked(PortableStartState state) => new()
    {
        ProjectName = "Sales project",
        StartState = state,
        Profiles = ["crm"],
        Apis = ["crm-api"],
        Scripts = ["monthly_report", "fetch_rates"],
        SavedWorkspaces = ["sales_2026"],
        SharedFolders = ["docs"],
    };

    [Fact]
    public async Task A_copy_holds_what_was_ticked_and_nothing_else()
    {
        var (source, _, _) = await SourceAsync();
        await using var disposing = source;

        var result = await source.ExportAsync(Ticked(PortableStartState.NeedsReview));

        Assert.Equal(source.Zip(), result.Path);
        Assert.Equal(new FileInfo(source.Zip()).Length, result.Bytes);
        Assert.Equal((1, 1, 2, 1, 1, false), (result.Profiles, result.Apis, result.Scripts, result.SavedWorkspaces, result.SharedFolders, result.PythonRuntime));
        string[] expected =
        [
            ".portable",
            "Update.exe",
            "current/.hidden.json",
            "current/LocalMcp.dll",
            "current/LocalMcp.exe",
            "current/empty/",
            "current/runtimes/win-x64/native/duckdb.dll",
            "current/sq.version",
            "local-mcp.exe",
            "project/files/docs/",
            "project/files/docs/readme.txt",
            "project/files/docs/sub/deep/data.csv",
            "project/project.json",
            "project/settings/api-sources.json",
            "project/settings/profiles.json",
            "project/settings/scripts.json",
            "project/settings/shared-folders.json",
            "project/workspaces-saved/sales_2026.duckdb",
        ];
        Assert.Equal(expected, PortableCopyFixture.Entries(source.Zip()).Order(StringComparer.Ordinal));

        var copy = source.Unpack(source.Zip());
        Assert.Equal(copy.Folder, AppPaths.FindPortableRoot(copy.File("current")));
        Assert.True(AppPaths.Resolve(copy.File("current"), "any").IsPortable);
        Assert.Equal(0, new FileInfo(copy.File(".portable")).Length);
        Assert.True(Directory.Exists(copy.File("current", "empty")));
        Assert.Equal(["crm"], (await copy.Profiles.ListAsync(Ct)).Select(p => p.Name));
        Assert.Equal(["crm-api"], (await copy.Apis.ListAsync(Ct)).Select(a => a.Name));
        Assert.Equal(["fetch_rates", "monthly_report"], (await copy.Scripts.ListAsync(Ct)).Select(s => s.Name));
        Assert.Equal(["sales_2026"], (await copy.Saved.ListAsync(Ct)).Select(w => w.Name));
        Assert.Equal("hello", File.ReadAllText(copy.File("project", "files", "docs", "readme.txt")));
        Assert.Equal("a,b\n1,2\n", File.ReadAllText(copy.File("project", "files", "docs", "sub", "deep", "data.csv")));

        // Nothing is left behind here either.
        Assert.False(Directory.Exists(Path.Combine(source.Paths.DataDirectory, "portable-export")));
        Assert.Equal(["copy.zip"], Directory.EnumerateFileSystemEntries(source.Out).Select(Path.GetFileName));
    }

    [Fact]
    public async Task The_project_file_has_a_new_id_and_the_chosen_name()
    {
        var (source, _, _) = await SourceAsync();
        await using var disposing = source;

        await source.ExportAsync(Ticked(PortableStartState.NeedsReview) with { ProjectName = "  Sales project  " }, source.Zip("a.zip"));
        await source.ExportAsync(Ticked(PortableStartState.ReadyToUse), source.Zip("b.zip"));

        var first = source.Unpack(source.Zip("a.zip")).Project.Current!;
        var second = source.Unpack(source.Zip("b.zip")).Project.Current!;
        Assert.Equal("Sales project", first.Name);
        Assert.Equal(PortableLayout.FormatVersion, first.Format);
        Assert.Null(first.LastOpenedBy);
        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task A_copy_that_needs_review_is_as_an_import_leaves_it()
    {
        var (source, crm, api) = await SourceAsync();
        await using var disposing = source;

        await source.ExportAsync(Ticked(PortableStartState.NeedsReview) with { IncludeUsernames = true });

        var copy = source.Unpack(source.Zip());
        var profile = Assert.Single(await copy.Profiles.ListAsync(Ct));
        Assert.False(profile.EnabledForAgents);
        Assert.Equal(WriteMode.Never, profile.WriteMode);
        Assert.NotEqual(crm.Id, profile.Id);
        Assert.Equal(QueryLimits.Default, profile.QueryCeiling);
        Assert.Equal("Customers and orders.", profile.Description);

        var copiedApi = Assert.Single(await copy.Apis.ListAsync(Ct));
        Assert.False(copiedApi.EnabledForAgents);
        Assert.Equal(WriteMode.Never, copiedApi.WriteMode);
        Assert.NotEqual(api.Id, copiedApi.Id);
        Assert.Equal(30, copiedApi.RequestsPerMinute);
        Assert.Equal(["/customers"], copiedApi.AllowedPaths);

        var originals = await source.Scripts.ListAsync(Ct);
        var scripts = await copy.Scripts.ListAsync(Ct);
        Assert.Equal(2, scripts.Count);
        Assert.All(scripts, script =>
        {
            Assert.True(script.NeedsReview);
            Assert.False(script.EnabledForAgents);
            Assert.False(script.AllowWritesWithoutAsking);
            Assert.False(script.RunWithoutAsking);
            var original = originals.Single(o => o.Name == script.Name);
            Assert.NotEqual(original.Id, script.Id);
            Assert.Equal(original.Source, script.Source);
            Assert.Equal(original.Language, script.Language);
        });
        Assert.Equal([new ScriptParameter("month", "YYYY-MM")], scripts.Single(s => s.Name == "monthly_report").Parameters);

        // Python is off and the limits are the defaults: neither settings file is in the copy.
        Assert.False(File.Exists(copy.Python.FilePath));
        Assert.False(copy.Python.Current.Enabled);
        Assert.Empty(copy.Python.Current.AllowedPackages);
        Assert.False(File.Exists(copy.WorkspaceSettings.FilePath));

        // No record of where the rows came from: every table is of unknown origin.
        var saved = Assert.Single(await copy.Saved.ListAsync(Ct));
        Assert.Null(saved.Problem);
        Assert.Equal(["orders"], saved.Tables);
        Assert.True(saved.HasUnknownOrigin);
        Assert.Empty(saved.Sources);
        Assert.DoesNotContain(PortableCopyFixture.Entries(source.Zip()), e => e.EndsWith(".sources.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_copy_that_is_ready_to_use_keeps_the_state()
    {
        var (source, crm, api) = await SourceAsync();
        await using var disposing = source;

        await source.ExportAsync(Ticked(PortableStartState.ReadyToUse));

        var copy = source.Unpack(source.Zip());
        var profile = Assert.Single(await copy.Profiles.ListAsync(Ct));
        Assert.True(profile.EnabledForAgents);
        Assert.Equal(WriteMode.Allow, profile.WriteMode);
        Assert.Equal(crm.Id, profile.Id);
        Assert.Equal(crm.QueryCeiling, profile.QueryCeiling);

        var copiedApi = Assert.Single(await copy.Apis.ListAsync(Ct));
        Assert.True(copiedApi.EnabledForAgents);
        Assert.Equal(WriteMode.Ask, copiedApi.WriteMode);
        Assert.Equal(api.Id, copiedApi.Id);

        var originals = await source.Scripts.ListAsync(Ct);
        var scripts = await copy.Scripts.ListAsync(Ct);
        var report = scripts.Single(s => s.Name == "monthly_report");
        Assert.Equal(originals.Single(o => o.Name == "monthly_report").Id, report.Id);
        Assert.True(report.EnabledForAgents);
        Assert.True(report.AllowWritesWithoutAsking);
        Assert.False(report.NeedsReview);
        var rates = scripts.Single(s => s.Name == "fetch_rates");
        Assert.True(rates.RunWithoutAsking);
        Assert.Equal(ScriptLanguage.Python, rates.Language);

        Assert.True(copy.Python.Current.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(90), copy.Python.Current.Timeout);
        Assert.Equal(["requests"], copy.Python.Current.AllowedPackages);
        Assert.Null(copy.WorkspaceSettings.Problem);
        Assert.Equal(new QueryLimits(123, 16 * 1024, TimeSpan.FromSeconds(20)), copy.WorkspaceSettings.Current.QueryLimits);

        // The record of the rows' origin came along and still fits the file.
        var saved = Assert.Single(await copy.Saved.ListAsync(Ct));
        Assert.False(saved.HasUnknownOrigin);
        Assert.Equal([new SourceProfile(crm.Id, "crm")], saved.SourceProfiles);
    }

    [Theory]
    [InlineData(PortableStartState.NeedsReview)]
    [InlineData(PortableStartState.ReadyToUse)]
    public async Task A_profile_and_an_api_carry_only_what_a_package_template_may(PortableStartState state)
    {
        var (source, _, _) = await SourceAsync();
        await using var disposing = source;

        await source.ExportAsync(Ticked(state) with { IncludeUsernames = false, IncludeApiHeaders = false }, source.Zip("without.zip"));
        await source.ExportAsync(Ticked(state) with { IncludeUsernames = true, IncludeApiHeaders = true }, source.Zip("with.zip"));

        var without = source.Unpack(source.Zip("without.zip"));
        var bare = Assert.Single(await without.Profiles.ListAsync(Ct)).ConnectionString;
        Assert.Contains("db.example.test", bare, StringComparison.Ordinal);
        Assert.Contains("5433", bare, StringComparison.Ordinal);
        Assert.Contains("sales", bare, StringComparison.Ordinal);
        Assert.DoesNotContain("niko_user", bare, StringComparison.Ordinal);
        Assert.Empty(Assert.Single(await without.Apis.ListAsync(Ct)).DefaultHeaders);

        var with = source.Unpack(source.Zip("with.zip"));
        var named = Assert.Single(await with.Profiles.ListAsync(Ct)).ConnectionString;
        Assert.Contains("niko_user", named, StringComparison.Ordinal);
        var headers = Assert.Single(await with.Apis.ListAsync(Ct)).DefaultHeaders;
        Assert.Equal("acme-4711", headers["X-Tenant"]);

        // Paths of files on the sender's computer never travel, whatever was ticked.
        foreach (var zip in new[] { "without.zip", "with.zip" })
        {
            var text = string.Concat(PortableCopyFixture.Contents(source.Zip(zip)).Where(e => e.Key.StartsWith("project/settings/", StringComparison.Ordinal)).Select(e => System.Text.Encoding.UTF8.GetString(e.Value)));
            Assert.DoesNotContain("pgpass", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("client.crt", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(PortableStartState.NeedsReview)]
    [InlineData(PortableStartState.ReadyToUse)]
    public async Task A_copied_folder_is_shared_from_the_copys_files_folder(PortableStartState state)
    {
        var (source, _, _) = await SourceAsync();
        await using var disposing = source;
        var original = (await source.SharedFolders.ListAsync(Ct)).Single(f => f.Name == "docs");

        await source.ExportAsync(Ticked(state));

        var copy = source.Unpack(source.Zip());
        var folder = Assert.Single(copy.SharedFolders());
        Assert.Equal("docs", folder.Name);
        Assert.Equal(FolderAccess.ReadWrite, folder.Access);
        Assert.Equal(@"files\docs", folder.Path);
        Assert.Equal(state == PortableStartState.ReadyToUse, folder.Id == original.Id);

        // The stored path is one the project's path rule accepts, and it leads to the copied files.
        Assert.True(ProjectPaths.TryResolve(copy.Paths, folder.Path, out var full));
        Assert.Equal(copy.File("project", "files", "docs"), full);
        Assert.True(File.Exists(Path.Combine(full, "readme.txt")));
        Assert.False(Directory.Exists(copy.File("project", "files", "private")));
    }

    [Fact]
    public async Task An_empty_shared_folder_still_exists_in_the_copy()
    {
        await using var source = new PortableCopyFixture();
        await source.ShareAsync("inbox", FolderAccess.ReadWrite);

        await source.ExportAsync(new PortableCopyRequest { ProjectName = "p", SharedFolders = ["inbox"] });

        var copy = source.Unpack(source.Zip());
        Assert.True(Directory.Exists(copy.File("project", "files", "inbox")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(copy.File("project", "files", "inbox")));
    }

    [Fact]
    public async Task A_copy_with_nothing_ticked_is_the_program_and_an_empty_project()
    {
        var (source, _, _) = await SourceAsync();
        await using var disposing = source;

        var result = await source.ExportAsync(new PortableCopyRequest { ProjectName = "Empty" });

        Assert.Equal((0, 0, 0, 0, 0, false), (result.Profiles, result.Apis, result.Scripts, result.SavedWorkspaces, result.SharedFolders, result.PythonRuntime));
        Assert.Equal(["project/project.json"], PortableCopyFixture.Entries(source.Zip()).Where(e => e.StartsWith("project/", StringComparison.Ordinal)));
        var copy = source.Unpack(source.Zip());
        Assert.Equal("Empty", copy.Project.Current!.Name);
        Assert.Empty(await copy.Profiles.ListAsync(Ct));
    }

    [Fact]
    public async Task Names_are_matched_without_case_and_once()
    {
        var (source, _, _) = await SourceAsync();
        await using var disposing = source;

        var result = await source.ExportAsync(new PortableCopyRequest
        {
            ProjectName = "p",
            Profiles = ["CRM", "crm"],
            Scripts = ["Monthly_Report", "monthly_report"],
            SavedWorkspaces = ["SALES_2026"],
            SharedFolders = ["Docs", "docs"],
        });

        Assert.Equal((1, 1, 1, 1), (result.Profiles, result.Scripts, result.SavedWorkspaces, result.SharedFolders));
        var entries = PortableCopyFixture.Entries(source.Zip());
        Assert.Contains("project/workspaces-saved/sales_2026.duckdb", entries);
        Assert.Contains("project/files/docs/readme.txt", entries);
    }

    [Fact]
    public async Task Python_goes_in_only_when_ticked_and_the_packages_separately()
    {
        await using var source = new PortableCopyFixture();
        source.InstallPython();

        await source.ExportAsync(new PortableCopyRequest { ProjectName = "p", IncludePythonPackages = true }, source.Zip("none.zip"));
        var runtime = await source.ExportAsync(new PortableCopyRequest { ProjectName = "p", IncludePythonRuntime = true }, source.Zip("runtime.zip"));
        await source.ExportAsync(new PortableCopyRequest { ProjectName = "p", IncludePythonRuntime = true, IncludePythonPackages = true }, source.Zip("packages.zip"));

        static List<string> Python(string zip) => PortableCopyFixture.Entries(zip).Where(e => e.StartsWith("project/python/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.Empty(Python(source.Zip("none.zip")));
        Assert.True(runtime.PythonRuntime);
        string[] expected =
        [
            "project/python/cpython/cpython-3.14.10-windows-x86_64-none/Lib/os.py",
            "project/python/cpython/cpython-3.14.10-windows-x86_64-none/python.exe",
            "project/python/install.json",
            "project/python/uv/uv.exe",
        ];
        Assert.Equal(expected, Python(source.Zip("runtime.zip")));
        Assert.Equal(["project/python/cache/archive-v0/abc123/six.py", .. expected], Python(source.Zip("packages.zip")));
    }
}
