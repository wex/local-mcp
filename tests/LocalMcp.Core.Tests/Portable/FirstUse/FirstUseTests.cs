using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Portable.FirstUse;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Scripts;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Portable.FirstUse;

/// <summary>First use of a portable project on a computer (WP 12F), over the real stores.</summary>
public sealed class FirstUseTests
{
    private static CancellationToken Ct => FirstUseFixture.Ct;

    [Fact]
    public async Task The_summary_counts_and_lists_what_the_project_holds()
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);

        var summary = await project.Service.GetPendingAsync(Ct);

        Assert.NotNull(summary);
        Assert.Equal(FirstUseFixture.ProjectName, summary.ProjectName);
        Assert.Equal(5, summary.Profiles);
        Assert.Equal(3, summary.Apis);
        Assert.Equal(2, summary.JavaScriptScripts);
        Assert.Equal(2, summary.PythonScripts);
        Assert.Equal(1, summary.SavedWorkspaces);
        Assert.Equal(2, summary.SharedFolders);
        Assert.Equal(["warehouse", "crm"], summary.WritesWithoutAsking);
        Assert.Equal(["runner", "writer"], summary.ScriptsWithoutAsking);
        Assert.True(summary.PythonOn);
        Assert.True(summary.ActsWithoutAsking);
        Assert.Equal(["documents"], summary.AbsoluteFolders);
        Assert.Equal(["elsewhere"], summary.AbsoluteSqliteProfiles);

        // warehouse and shop, crm and graph: SQLite and an API without authentication have no secret.
        Assert.Equal(4, summary.SecretsToEnter);
    }

    [Fact]
    public async Task A_project_that_only_asks_first_has_nothing_in_the_warning()
    {
        await using var project = new FirstUseFixture();
        await project.Profiles.SaveAsync(SampleProject.Shop, Ct);
        await project.Scripts.SaveAsync(SampleProject.Plain, Ct);

        var summary = await project.Service.GetPendingAsync(Ct);

        Assert.NotNull(summary);
        Assert.False(summary.ActsWithoutAsking);
        Assert.Empty(summary.WritesWithoutAsking);
        Assert.Empty(summary.ScriptsWithoutAsking);
        Assert.Empty(summary.AbsoluteFolders);
        Assert.Empty(summary.AbsoluteSqliteProfiles);
        Assert.Equal(1, summary.SecretsToEnter);
    }

    [Fact]
    public async Task Asking_and_closing_changes_nothing()
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        var before = project.Snapshot();

        Assert.NotNull(await project.Service.GetPendingAsync(Ct));

        Assert.Equal(before, project.Snapshot());
        Assert.False(Directory.Exists(project.Paths.MachineDirectory));

        // The next start asks again.
        await using var next = project.Reopen();
        Assert.NotNull(await next.Service.GetPendingAsync(Ct));
        Assert.Equal(before, next.Snapshot());
    }

    [Fact]
    public async Task Use_as_is_keeps_the_project_except_paths_outside_it()
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        var profiles = await project.Profiles.ListAsync(Ct);
        var apis = await project.Apis.ListAsync(Ct);
        var scripts = await project.Scripts.ListAsync(Ct);

        await project.Service.UseAsIsAsync(Ct);

        // Only the SQLite profile whose database is outside the project changed: it is off.
        var after = await project.Profiles.ListAsync(Ct);
        Assert.Equal(
            profiles.Select(p => p.Name == "elsewhere" ? p with { EnabledForAgents = false } : p),
            after);
        Assert.True(after.Single(p => p.Name == "in-project").EnabledForAgents);
        Assert.Equal(WriteMode.Allow, after.Single(p => p.Name == "warehouse").WriteMode);

        Assert.Equal(apis.Select(a => (a.Id, a.Name, a.WriteMode, a.EnabledForAgents)), (await project.Apis.ListAsync(Ct)).Select(a => (a.Id, a.Name, a.WriteMode, a.EnabledForAgents)));
        Assert.Equal(scripts, await project.Scripts.ListAsync(Ct));
        Assert.Equal(SampleProject.Python, project.Python.Current, PythonComparer.Instance);

        // The folder outside the project is gone, the one inside it stays.
        Assert.Equal(["reports"], (await project.Folders.ListAsync(Ct)).Select(f => f.Name));

        // The saved workspace still knows where its table came from.
        var saved = Assert.Single(await project.Manager.Saved.ListAsync(Ct));
        Assert.False(saved.HasUnknownOrigin);
        Assert.Equal("warehouse", Assert.Single(saved.SourceProfiles).Name);

        var answer = project.ReadAnswer();
        Assert.Equal("as-is", (string?)answer["choice"]);
        Assert.Equal(FirstUseFixture.Now, DateTimeOffset.Parse((string)answer["answered"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(await project.Service.GetPendingAsync(Ct));
    }

    [Fact]
    public async Task Review_first_leaves_what_a_package_import_leaves()
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        Assert.False(Assert.Single(await project.Manager.Saved.ListAsync(Ct)).HasUnknownOrigin);

        await project.Service.ReviewFirstAsync(Ct);

        var profiles = await project.Profiles.ListAsync(Ct);
        Assert.Equal(5, profiles.Count);
        Assert.All(profiles, p => Assert.Equal((false, WriteMode.Never), (p.EnabledForAgents, p.WriteMode)));

        var apis = await project.Apis.ListAsync(Ct);
        Assert.Equal(3, apis.Count);
        Assert.All(apis, a => Assert.Equal((false, WriteMode.Never), (a.EnabledForAgents, a.WriteMode)));

        var scripts = await project.Scripts.ListAsync(Ct);
        Assert.Equal(4, scripts.Count);
        Assert.All(scripts, s =>
        {
            Assert.False(s.EnabledForAgents);
            Assert.True(s.NeedsReview);
            Assert.False(s.AllowWritesWithoutAsking);
            Assert.False(s.RunWithoutAsking);
        });

        // The source and the rest of each item are as they were.
        Assert.Equal(SampleProject.PythonSource, scripts.Single(s => s.Name == "runner").Source);
        Assert.Equal(SampleProject.Warehouse.ConnectionString, profiles.Single(p => p.Name == "warehouse").ConnectionString);
        Assert.Equal(new ApiAuth { Kind = ApiAuthKind.ApiKeyHeader, Name = "X-Api-Key" }, apis.Single(a => a.Name == "graph").Auth);

        // Python is off; its other settings stay.
        Assert.Equal(SampleProject.Python with { Enabled = false }, project.Python.Current, PythonComparer.Instance);

        // The saved workspace is there, with tables of unknown origin.
        var saved = Assert.Single(await project.Manager.Saved.ListAsync(Ct));
        Assert.Null(saved.Problem);
        Assert.Equal(["orders"], saved.Tables);
        Assert.True(saved.HasUnknownOrigin);
        Assert.Empty(saved.Sources);

        Assert.Equal(["reports"], (await project.Folders.ListAsync(Ct)).Select(f => f.Name));

        Assert.Equal("review", (string?)project.ReadAnswer()["choice"]);
        Assert.Null(await project.Service.GetPendingAsync(Ct));

        // And it is what the next start reads from the files.
        await using var next = project.Reopen();
        Assert.Null(await next.Service.GetPendingAsync(Ct));
        Assert.All(await next.Profiles.ListAsync(Ct), p => Assert.False(p.EnabledForAgents));
        Assert.All(await next.Scripts.ListAsync(Ct), s => Assert.True(s.NeedsReview));
        Assert.False(next.Python.Current.Enabled);
        Assert.True(Assert.Single(await next.Manager.Saved.ListAsync(Ct)).HasUnknownOrigin);
    }

    [Fact]
    public async Task The_answer_is_remembered_for_one_account_on_one_computer()
    {
        await using var first = new FirstUseFixture("id-a");
        await SampleProject.FillAsync(first);
        await first.Service.UseAsIsAsync(Ct);
        Assert.True(File.Exists(Path.Combine(first.Paths.ProjectDirectory!, "machine", "id-a", "first-use.json")));

        // The same account on the same computer is not asked again.
        await using var again = first.Reopen();
        Assert.Null(await again.Service.GetPendingAsync(Ct));

        // Another computer, or another account, is: for all the app knows, someone sent the folder.
        await using var other = first.Reopen("id-b");
        var summary = await other.Service.GetPendingAsync(Ct);
        Assert.NotNull(summary);
        Assert.Equal(["warehouse", "crm"], summary.WritesWithoutAsking);
        Assert.Empty(summary.AbsoluteFolders);
        Assert.False(File.Exists(other.AnswerPath));

        await other.Service.ReviewFirstAsync(Ct);

        Assert.Equal("review", (string?)other.ReadAnswer()["choice"]);
        Assert.Equal("as-is", (string?)first.ReadAnswer()["choice"]);
        Assert.Null(await other.Service.GetPendingAsync(Ct));
    }

    [Theory]
    [InlineData(JsonPythonSettings.FileName)]
    [InlineData(JsonScriptLibrary.FileName)]
    [InlineData(JsonProfileStore.FileName)]
    [InlineData(JsonApiSourceStore.FileName)]
    [InlineData(JsonSharedFolders.FileName)]
    public async Task Review_first_records_the_answer_only_after_every_store_was_written(string failingFile)
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        Assert.NotNull(await project.Service.GetPendingAsync(Ct));
        MakeUnwritable(project.SettingsFile(failingFile));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => project.Service.ReviewFirstAsync(Ct));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.False(File.Exists(project.AnswerPath));
        Assert.NotNull(await project.Service.GetPendingAsync(Ct));
    }

    [Theory]
    [InlineData(JsonProfileStore.FileName)]
    [InlineData(JsonSharedFolders.FileName)]
    public async Task Use_as_is_records_the_answer_only_after_every_store_was_written(string failingFile)
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        Assert.NotNull(await project.Service.GetPendingAsync(Ct));
        MakeUnwritable(project.SettingsFile(failingFile));

        await Assert.ThrowsAsync<LocalMcpException>(() => project.Service.UseAsIsAsync(Ct));

        Assert.False(File.Exists(project.AnswerPath));
        Assert.NotNull(await project.Service.GetPendingAsync(Ct));
    }

    [Fact]
    public async Task An_answer_that_failed_can_be_given_again_at_the_next_start()
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        Assert.NotNull(await project.Service.GetPendingAsync(Ct));
        var folders = project.SettingsFile(JsonSharedFolders.FileName);
        var content = File.ReadAllBytes(folders);
        MakeUnwritable(folders);
        await Assert.ThrowsAsync<LocalMcpException>(() => project.Service.ReviewFirstAsync(Ct));

        // The user fixes the file; the half-done answer left everything else turned off already.
        Directory.Delete(folders);
        File.WriteAllBytes(folders, content);
        await using var next = project.Reopen();
        var summary = await next.Service.GetPendingAsync(Ct);
        Assert.NotNull(summary);
        Assert.False(summary.ActsWithoutAsking);
        Assert.Equal(["documents"], summary.AbsoluteFolders);

        await next.Service.ReviewFirstAsync(Ct);

        Assert.Null(await next.Service.GetPendingAsync(Ct));
        Assert.Equal(["reports"], (await next.Folders.ListAsync(Ct)).Select(f => f.Name));
    }

    [Fact]
    public async Task A_second_answer_changes_nothing()
    {
        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        await project.Service.UseAsIsAsync(Ct);
        var before = project.Snapshot();

        await project.Service.ReviewFirstAsync(Ct);

        Assert.Equal(before, project.Snapshot());
        Assert.Equal(WriteMode.Allow, (await project.Profiles.FindAsync("warehouse", Ct))!.WriteMode);
    }

    [Fact]
    public async Task An_empty_project_never_asks()
    {
        await using var project = new FirstUseFixture();

        Assert.Null(await project.Service.GetPendingAsync(Ct));

        // Recorded, so what the user adds from now on is never asked about on this computer.
        Assert.Equal("empty", (string?)project.ReadAnswer()["choice"]);
        await project.Profiles.SaveAsync(SampleProject.Warehouse, Ct);
        await using var next = project.Reopen();
        Assert.Null(await next.Service.GetPendingAsync(Ct));
    }

    [Theory]
    [InlineData("python")]
    [InlineData("folder")]
    [InlineData("script")]
    [InlineData("api")]
    [InlineData("workspace")]
    public async Task One_thing_of_any_kind_is_enough_to_ask(string kind)
    {
        await using var project = new FirstUseFixture();
        switch (kind)
        {
            case "python":
                await project.Python.SaveAsync(new PythonSettings { Enabled = true }, Ct);
                break;
            case "folder":
                project.WriteSharedFolders(("documents", project.OutsideFolder, FolderAccess.ReadOnly));
                break;
            case "script":
                await project.Scripts.SaveAsync(SampleProject.Plain, Ct);
                break;
            case "api":
                await project.Apis.SaveAsync(SampleProject.Open, Ct);
                break;
            default:
                await project.SaveWorkspaceAsync("sales", new SourceProfile(Guid.NewGuid(), "gone"));
                break;
        }

        var summary = await project.Service.GetPendingAsync(Ct);

        Assert.NotNull(summary);
        Assert.Equal(kind == "python", summary.PythonOn);
        Assert.Equal(kind == "folder" ? 1 : 0, summary.SharedFolders);
        Assert.Equal(kind == "script" ? 1 : 0, summary.JavaScriptScripts);
        Assert.Equal(kind == "api" ? 1 : 0, summary.Apis);
        Assert.Equal(kind == "workspace" ? 1 : 0, summary.SavedWorkspaces);
        Assert.False(File.Exists(project.AnswerPath));
    }

    [Fact]
    public async Task An_installed_copy_never_asks_and_is_never_changed()
    {
        var paths = AppPaths.ForTemp();
        var profiles = new InMemoryProfileStore(SampleProject.Warehouse, SampleProject.Elsewhere);
        var folders = new InMemorySharedFolders(new SharedFolder { Name = "documents", Path = Path.Combine(Path.GetTempPath(), "documents") });
        var python = new InMemoryPythonSettings(SampleProject.Python);
        var scripts = new InMemoryScriptLibrary(SampleProject.Runner);
        var service = new FirstUseService(
            paths,
            new FakeProjectStore(),
            profiles,
            new InMemoryApiSourceStore(SampleProject.Crm),
            scripts,
            folders,
            python,
            new InMemorySavedWorkspaces(),
            TimeProvider.System);

        Assert.Null(await service.GetPendingAsync(Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UseAsIsAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviewFirstAsync(Ct));
        Assert.False(Directory.Exists(paths.SettingsDirectory));
        Assert.Single(await folders.ListAsync(Ct));
        Assert.All(await profiles.ListAsync(Ct), p => Assert.True(p.EnabledForAgents));
        Assert.True(python.Current.Enabled);
        Assert.True(Assert.Single(await scripts.ListAsync(Ct)).RunWithoutAsking);
    }

    [Fact]
    public async Task Paths_written_relative_to_the_project_stay()
    {
        // The shared folder store keeps a folder in the project's files as "files\..." (WP 12C).
        var folders = new InMemorySharedFolders(
            new SharedFolder { Name = "all-files", Path = "files", Access = FolderAccess.ReadWrite },
            new SharedFolder { Name = "reports", Path = @"files\reports" },
            new SharedFolder { Name = "slashes", Path = "files/in/out" },
            new SharedFolder { Name = "climbs-out", Path = @"files\..\..\elsewhere" },
            new SharedFolder { Name = "settings", Path = "settings" },
            new SharedFolder { Name = "documents", Path = Path.Combine(Path.GetTempPath(), "documents") });
        await using var project = new FirstUseFixture(folders: folders);
        var databases = new Dictionary<string, string>
        {
            ["in-project"] = @"files\data\shop.db",
            ["memory"] = ":memory:",
            ["beside-the-program"] = "shop.db",
            ["climbs-out"] = @"files\..\..\shop.db",
            ["uri"] = "file:files/shop.db?mode=rwc",
            ["elsewhere"] = Path.Combine(Path.GetTempPath(), "shop.db"),
        };
        foreach (var (name, path) in databases)
        {
            await project.Profiles.SaveAsync(TestProfiles.Sqlite(name, path), Ct);
        }

        var summary = await project.Service.GetPendingAsync(Ct);

        Assert.NotNull(summary);
        Assert.Equal(["climbs-out", "documents", "settings"], summary.AbsoluteFolders);
        Assert.Equal(["beside-the-program", "climbs-out", "elsewhere", "uri"], summary.AbsoluteSqliteProfiles);
        Assert.Equal(0, summary.SecretsToEnter);

        await project.Service.UseAsIsAsync(Ct);

        Assert.Equal(["all-files", "reports", "slashes"], (await folders.ListAsync(Ct)).Select(f => f.Name));
        Assert.Equal(
            ["in-project", "memory"],
            (await project.Profiles.ListAsync(Ct)).Where(p => p.EnabledForAgents).Select(p => p.Name));
    }

    [Fact]
    public async Task No_secret_is_read_or_written()
    {
        // The service has no secret store at all; an answer creates the machine folder with one file in it.
        Assert.DoesNotContain(
            typeof(FirstUseService).GetConstructors().Single().GetParameters(),
            p => p.ParameterType == typeof(ISecretStore));

        await using var project = new FirstUseFixture();
        await SampleProject.FillAsync(project);
        await project.Service.ReviewFirstAsync(Ct);

        Assert.Equal(["first-use.json"], Directory.EnumerateFileSystemEntries(project.Paths.MachineDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public void The_module_registers_the_service_unless_one_is_there()
    {
        var services = new ServiceCollection();
        new FirstUseModule().Register(services);
        Assert.Equal(typeof(FirstUseService), Assert.Single(services, d => d.ServiceType == typeof(IFirstUse)).ImplementationType);

        var fake = new FakeFirstUse();
        var overridden = new ServiceCollection().AddSingleton<IFirstUse>(fake);
        new FirstUseModule().Register(overridden);
        Assert.Same(fake, Assert.Single(overridden, d => d.ServiceType == typeof(IFirstUse)).ImplementationInstance);
    }

    /// <summary>
    /// Puts a folder where a settings file is, after its store has read it: the store's next
    /// write fails on every system (a read-only file would not stop a rename on Linux).
    /// </summary>
    private static void MakeUnwritable(string file)
    {
        File.Delete(file);
        Directory.CreateDirectory(file);
    }

    private sealed class PythonComparer : IEqualityComparer<PythonSettings>
    {
        public static readonly PythonComparer Instance = new();

        public bool Equals(PythonSettings? x, PythonSettings? y) =>
            x is not null && y is not null
            && x.Enabled == y.Enabled && x.Timeout == y.Timeout && x.MemoryLimitBytes == y.MemoryLimitBytes
            && x.AllowedPackages.SequenceEqual(y.AllowedPackages);

        public int GetHashCode(PythonSettings obj) => obj.Enabled.GetHashCode();
    }
}
