using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Portable.Export;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Portable.Export;

/// <summary>WP 12E: writing the zip: the program's files, refusals, overwrite, cancellation, sizes.</summary>
public sealed class PortableCopyWritingTests
{
    private static CancellationToken Ct => PortableCopyFixture.Ct;

    private static PortableCopyRequest Named(string name = "Project") => new() { ProjectName = name };

    private static async Task<LocalMcpException> RefusedAsync(PortableCopyFixture source, PortableCopyRequest request, string? zip = null, bool overwrite = false)
    {
        var error = await Assert.ThrowsAsync<LocalMcpException>(() => source.ExportAsync(request, zip, overwrite));
        Assert.Equal(ErrorCode.Usage, error.Code);
        return error;
    }

    [Fact]
    public async Task The_programs_files_are_byte_for_byte_and_nothing_else_of_its_folder_goes()
    {
        await using var source = new PortableCopyFixture();

        await source.ExportAsync(Named());

        var contents = PortableCopyFixture.Contents(source.Zip());
        Assert.All(source.ProgramFiles, file => Assert.Equal(file.Value, contents[file.Key]));
        Assert.Empty(contents[".portable"]);
        Assert.False(File.Exists(Path.Combine(source.AppRoot, ".portable")), "The installed copy itself has no marker.");
        Assert.DoesNotContain(contents.Keys, e => e.StartsWith("packages/", StringComparison.OrdinalIgnoreCase) || e == "notes.txt");
        Assert.Equal(
            source.ProgramFiles.Keys.Concat([".portable", "current/empty/", "project/project.json"]).Order(StringComparer.Ordinal),
            contents.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_development_build_cannot_make_a_copy_and_says_why()
    {
        await using var source = new PortableCopyFixture(withProgram: false);

        Assert.Contains("development build", source.Exporter.UnavailableReason, StringComparison.Ordinal);
        var error = await RefusedAsync(source, Named());
        Assert.Equal(source.Exporter.UnavailableReason, error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));

        // The size of the rest can still be shown.
        var estimate = await source.Exporter.EstimateAsync(Named(), Ct);
        Assert.Equal(0, estimate.ProgramBytes);
        Assert.True(estimate.ProjectBytes > 0);
    }

    [Fact]
    public async Task The_reason_is_in_the_ui_language_for_the_user()
    {
        await using var source = new PortableCopyFixture(withProgram: false);
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fi-FI");
            var reason = source.Exporter.UnavailableReason;
            Assert.StartsWith("A portable copy", reason, StringComparison.Ordinal);
            Assert.StartsWith("Siirrettävän kopion", CoreText.ForUser(reason), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [Fact]
    public async Task An_installed_copy_without_the_stub_or_the_updater_is_not_a_source()
    {
        await using var source = new PortableCopyFixture();
        Assert.Null(source.Exporter.UnavailableReason);

        File.Delete(Path.Combine(source.AppRoot, PortableLayout.UpdaterExecutable));

        Assert.NotNull(source.Exporter.UnavailableReason);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("api")]
    [InlineData("script")]
    [InlineData("workspace")]
    [InlineData("folder")]
    public async Task An_unknown_name_is_refused_before_anything_is_written(string kind)
    {
        await using var source = new PortableCopyFixture();
        var request = kind switch
        {
            "profile" => Named() with { Profiles = ["nope"] },
            "api" => Named() with { Apis = ["nope"] },
            "script" => Named() with { Scripts = ["nope"] },
            "workspace" => Named() with { SavedWorkspaces = ["nope"] },
            _ => Named() with { SharedFolders = ["nope"] },
        };

        var error = await RefusedAsync(source, request);

        Assert.Contains("'nope'", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
        Assert.False(Directory.Exists(Path.Combine(source.Paths.DataDirectory, PortableCopyExporter.StagingFolderName)));
        await Assert.ThrowsAsync<LocalMcpException>(() => source.Exporter.EstimateAsync(request, Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\u0007name")]
    public async Task A_bad_project_name_is_refused(string name)
    {
        await using var source = new PortableCopyFixture();

        var error = await RefusedAsync(source, Named(name));

        Assert.Contains("project name", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
    }

    [Fact]
    public async Task A_project_name_of_101_characters_is_refused_and_100_is_kept()
    {
        await using var source = new PortableCopyFixture();

        await RefusedAsync(source, Named(new string('a', PortableLayout.MaxNameLength + 1)));
        await source.ExportAsync(Named(new string('a', PortableLayout.MaxNameLength)));

        Assert.Equal(new string('a', PortableLayout.MaxNameLength), source.Unpack(source.Zip()).Project.Current!.Name);
    }

    [Fact]
    public async Task A_target_inside_a_copied_folder_or_the_apps_own_folders_is_refused()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadWrite, ("readme.txt", "hello"));
        Directory.CreateDirectory(Path.Combine(docs, "sub"));
        var request = Named() with { SharedFolders = ["docs"] };

        var inFolder = await RefusedAsync(source, request, Path.Combine(docs, "sub", "copy.zip"));
        Assert.Contains("'docs'", inFolder.Message, StringComparison.Ordinal);
        foreach (var own in new[] { source.ProgramDirectory, source.Paths.DataDirectory, source.Paths.SettingsDirectory })
        {
            var error = await RefusedAsync(source, request, Path.Combine(own, "copy.zip"));
            Assert.Contains("own folders", error.Message, StringComparison.Ordinal);
        }

        Assert.Equal(["readme.txt", "sub"], Directory.EnumerateFileSystemEntries(docs).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(docs, "sub")));

        // A folder that is not copied is as good a place as any, and so is the folder next to the program.
        await source.ExportAsync(Named(), Path.Combine(docs, "copy.zip"));
        await source.ExportAsync(Named(), Path.Combine(source.AppRoot, "copy.zip"));
    }

    [Fact]
    public async Task A_target_reached_through_a_link_into_a_copied_folder_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadWrite, ("readme.txt", "hello"));
        var link = Path.Combine(source.Root, "way-in");
        Files.FilesSandbox.CreateJunction(link, docs);

        await RefusedAsync(source, Named() with { SharedFolders = ["docs"] }, Path.Combine(link, "copy.zip"));
    }

    [Theory]
    [InlineData("nul")]
    [InlineData("COM1.txt")]
    [InlineData("data.")]
    public async Task A_folder_name_that_cannot_be_a_folder_under_files_is_refused(string name)
    {
        await using var source = new PortableCopyFixture();
        await source.ShareAsync(name, FolderAccess.ReadOnly, ("readme.txt", "hello"));

        var error = await RefusedAsync(source, Named() with { SharedFolders = [name] });

        Assert.Contains($"'{name}'", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
    }

    [Fact]
    public async Task A_shared_folder_whose_folder_is_gone_is_refused()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs");
        Directory.Delete(docs);

        var error = await RefusedAsync(source, Named() with { SharedFolders = ["docs"] });

        Assert.Contains("missing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Python_that_is_not_installed_is_refused()
    {
        await using var source = new PortableCopyFixture();

        var error = await RefusedAsync(source, Named() with { IncludePythonRuntime = true });

        Assert.Contains("Python is not installed", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_existing_file_is_kept_unless_overwrite_is_asked()
    {
        await using var source = new PortableCopyFixture();
        File.WriteAllText(source.Zip(), "something else");

        var error = await RefusedAsync(source, Named());
        Assert.Contains("copy.zip", error.Message, StringComparison.Ordinal);
        Assert.Equal("something else", File.ReadAllText(source.Zip()));

        await source.ExportAsync(Named(), overwrite: true);
        Assert.Contains("project/project.json", PortableCopyFixture.Entries(source.Zip()));
        Assert.Equal(["copy.zip"], Directory.EnumerateFileSystemEntries(source.Out).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_target_folder_that_does_not_exist_is_a_usage_error()
    {
        await using var source = new PortableCopyFixture();

        var error = await RefusedAsync(source, Named(), Path.Combine(source.Out, "missing", "copy.zip"));

        Assert.StartsWith("The copy could not be written", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(source.Paths.DataDirectory, PortableCopyExporter.StagingFolderName)));
    }

    [Fact]
    public async Task Cancelling_leaves_no_file_behind()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs");
        PortableCopyFixture.Write(Path.Combine(docs, "big.bin"), 6 * 1024 * 1024);
        await source.Profiles.SaveAsync(new Profile { Name = "crm", Kind = DatabaseKind.Sqlite, ConnectionString = "Data Source=:memory:" }, Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Cancelled in the middle of the writing: the first report comes after the first half megabyte.
        var progress = new CallbackProgress(_ => cancel.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.ExportAsync(Named() with { Profiles = ["crm"], SharedFolders = ["docs"] }, progress: progress, cancellationToken: cancel.Token));

        Assert.True(progress.Reports > 0);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
        Assert.False(Directory.Exists(Path.Combine(source.Paths.DataDirectory, PortableCopyExporter.StagingFolderName)));

        // And a token that is already cancelled starts nothing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ExportAsync(Named(), cancellationToken: new CancellationToken(canceled: true)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
    }

    [Fact]
    public async Task Progress_is_the_uncompressed_bytes_written_and_ends_at_the_whole()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs");
        PortableCopyFixture.Write(Path.Combine(docs, "big.bin"), 3 * 1024 * 1024);
        var reports = new List<long>();
        var progress = new CallbackProgress(reports.Add);
        var request = Named() with { SharedFolders = ["docs"] };

        var estimate = await source.Exporter.EstimateAsync(request, Ct);
        await source.ExportAsync(request, progress: progress);

        var total = PortableCopyFixture.Contents(source.Zip()).Values.Sum(v => (long)v.Length);
        Assert.True(reports.Count > 3);
        Assert.Equal(reports.Order(), reports);
        Assert.Equal(total, reports[^1]);
        Assert.Equal(total, estimate.TotalBytes);
        Assert.Equal(3 * 1024 * 1024, estimate.FilesBytes);
        Assert.Equal(source.ProgramFiles.Values.Sum(v => (long)v.Length), estimate.ProgramBytes);
        Assert.Equal(0, estimate.PythonBytes);
    }

    [Fact]
    public async Task The_estimate_counts_each_part_and_writes_nothing()
    {
        await using var source = new PortableCopyFixture();
        source.InstallPython();
        var crm = new Profile { Name = "crm", Kind = DatabaseKind.PostgreSql, ConnectionString = "Host=db.example.test;Database=crm" };
        await source.Profiles.SaveAsync(crm, Ct);
        await source.SaveWorkspaceAsync("sales", new SourceProfile(crm.Id, crm.Name), rows: 50);
        await source.ShareAsync("docs", FolderAccess.ReadOnly, ("readme.txt", "hello"), (@"sub\data.csv", "a,b\n1,2\n"));
        var request = new PortableCopyRequest
        {
            ProjectName = string.Empty,
            Profiles = ["crm"],
            SavedWorkspaces = ["sales"],
            SharedFolders = ["docs"],
            IncludePythonRuntime = true,
            IncludePythonPackages = true,
        };

        var estimate = await source.Exporter.EstimateAsync(request, Ct);
        var withoutPackages = await source.Exporter.EstimateAsync(request with { IncludePythonPackages = false }, Ct);

        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
        Assert.False(Directory.Exists(Path.Combine(source.Paths.DataDirectory, PortableCopyExporter.StagingFolderName)));
        await source.ExportAsync(request with { ProjectName = "p" });
        var contents = PortableCopyFixture.Contents(source.Zip());
        long Sum(string prefix) => contents.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(e => (long)e.Value.Length);
        Assert.Equal(Sum("project/files/"), estimate.FilesBytes);
        Assert.Equal(Sum("project/python/"), estimate.PythonBytes);
        Assert.Equal("# six".Length, estimate.PythonBytes - withoutPackages.PythonBytes);
        Assert.Equal(source.ProgramFiles.Values.Sum(v => (long)v.Length), estimate.ProgramBytes);

        // The project file's name differs by a character or two; the saved workspace is the bulk.
        var project = Sum("project/project.json") + Sum("project/settings/") + Sum("project/workspaces-saved/");
        Assert.InRange(estimate.ProjectBytes, project - 64, project + 64);
        Assert.True(estimate.ProjectBytes > new FileInfo(Path.Combine(source.Paths.SavedWorkspacesDirectory, "sales.duckdb")).Length);
    }

    [Fact]
    public async Task A_sqlite_database_in_a_copied_folder_gets_the_relative_path()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadWrite, (@"db\shop.db", "sqlite file"));
        var other = await source.ShareAsync("other", FolderAccess.ReadOnly, ("left.db", "stays"));
        var elsewhere = PortableCopyFixture.WriteText(Path.Combine(source.Root, "elsewhere", "far.db"), "far");
        Task Save(string name, string dataSource) =>
            source.Profiles.SaveAsync(new Profile { Name = name, Kind = DatabaseKind.Sqlite, ConnectionString = $"Data Source={dataSource};Mode=ReadOnly" }, Ct);
        await Save("in_copied", Path.Combine(docs, "db", "shop.db"));

        // Another case names the same file only on a file system that ignores case.
        var upper = OperatingSystem.IsWindows();
        await Save("in_copied_upper", upper ? Path.Combine(docs, "db", "shop.db").ToUpperInvariant() : Path.Combine(docs, "db", "shop.db"));
        await Save("in_uncopied", Path.Combine(other, "left.db"));
        await Save("elsewhere", elsewhere);
        await Save("memory", ":memory:");
        await Save("new_file", Path.Combine(docs, "new", "later.db"));

        await source.ExportAsync(Named() with
        {
            StartState = PortableStartState.ReadyToUse,
            Profiles = ["in_copied", "in_copied_upper", "in_uncopied", "elsewhere", "memory", "new_file"],
            SharedFolders = ["docs"],
        });

        var copy = source.Unpack(source.Zip());
        var profiles = (await copy.Profiles.ListAsync(Ct)).ToDictionary(p => p.Name, p => new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(p.ConnectionString));
        Assert.Equal(@"files\docs\db\shop.db", profiles["in_copied"].DataSource);
        Assert.Equal(Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, profiles["in_copied"].Mode);
        Assert.Equal(@"files\docs\db\shop.db", profiles["in_copied_upper"].DataSource, ignoreCase: true);
        Assert.Equal(Path.Combine(other, "left.db"), profiles["in_uncopied"].DataSource);
        Assert.Equal(elsewhere, profiles["elsewhere"].DataSource);
        Assert.Equal(":memory:", profiles["memory"].DataSource);
        Assert.Equal(@"files\docs\new\later.db", profiles["new_file"].DataSource);

        // The relative path is one the project's path rule accepts and it names the copied database.
        Assert.True(ProjectPaths.TryResolve(copy.Paths, profiles["in_copied"].DataSource, out var database));
        Assert.Equal("sqlite file", File.ReadAllText(database));
    }

    [Fact]
    public async Task A_sqlite_database_in_the_deepest_copied_folder_takes_that_folders_name()
    {
        await using var source = new PortableCopyFixture();
        var outer = await source.ShareAsync("outer", FolderAccess.ReadOnly, (@"inner\shop.db", "sqlite file"));
        await source.SharedFolders.SaveAsync(new SharedFolder { Name = "inner", Path = Path.Combine(outer, "inner") }, Ct);
        await source.Profiles.SaveAsync(new Profile { Name = "shop", Kind = DatabaseKind.Sqlite, ConnectionString = "Data Source=" + Path.Combine(outer, "inner", "shop.db") }, Ct);

        await source.ExportAsync(Named() with { Profiles = ["shop"], SharedFolders = ["outer", "inner"] });

        var profile = Assert.Single(await source.Unpack(source.Zip()).Profiles.ListAsync(Ct));
        Assert.Contains(@"files\inner\shop.db", profile.ConnectionString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Staging_folders_left_by_a_crash_are_removed_by_the_next_copy()
    {
        await using var source = new PortableCopyFixture();
        var stale = Path.Combine(source.Paths.DataDirectory, PortableCopyExporter.StagingFolderName, Guid.NewGuid().ToString("N"));
        PortableCopyFixture.WriteText(Path.Combine(stale, "project", "settings", "profiles.json"), "{}");

        await source.ExportAsync(Named());

        Assert.False(Directory.Exists(Path.Combine(source.Paths.DataDirectory, PortableCopyExporter.StagingFolderName)));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_fails_the_copy_and_names_the_file()
    {
        await using var source = new PortableCopyFixture();
        var docs = await source.ShareAsync("docs", FolderAccess.ReadOnly, ("readme.txt", "hello"), ("locked.txt", "busy"));
        await using var held = new FileStream(Path.Combine(docs, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var error = await RefusedAsync(source, Named() with { SharedFolders = ["docs"] });

        Assert.Contains("project/files/docs/locked.txt", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(source.Out));
    }

    [Fact]
    public void The_module_registers_the_exporter()
    {
        var paths = AppPaths.ForTemp();
        var services = new ServiceCollection().AddSingleton(paths).AddServiceModules(typeof(ServiceModules).Assembly);
        using var provider = services.BuildServiceProvider();

        var exporter = provider.GetRequiredService<IPortableCopyExporter>();

        Assert.IsType<PortableCopyExporter>(exporter);
        Assert.Same(exporter, provider.GetRequiredService<IPortableCopyExporter>());

        // The tests' own program folder has no stub next to it.
        Assert.NotNull(exporter.UnavailableReason);
    }

    [Fact]
    public void The_running_program_is_found_next_to_the_stub_and_the_updater()
    {
        var root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var program = Directory.CreateDirectory(Path.Combine(root, "app", "current")).FullName;
            var installed = new AppPaths(Path.Combine(root, "settings"), Path.Combine(root, "data"));
            Assert.Null(new RunningProgramSource(installed, program).Find());

            File.WriteAllText(Path.Combine(root, "app", PortableLayout.StubExecutable), "stub");
            Assert.Null(new RunningProgramSource(installed, program).Find());
            File.WriteAllText(Path.Combine(root, "app", PortableLayout.UpdaterExecutable), "updater");
            Assert.Equal(new PortableProgram(Path.Combine(root, "app"), program), new RunningProgramSource(installed, program + Path.DirectorySeparatorChar).Find());

            // A portable copy: the root is the project's, wherever the program folder is.
            var portable = AppPaths.ForPortable(Path.Combine(root, "app"), "id");
            Assert.Equal(Path.Combine(root, "app"), new RunningProgramSource(portable, program).Find()!.Root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CallbackProgress(Action<long> onReport) : IProgress<long>
    {
        public int Reports { get; private set; }

        public void Report(long value)
        {
            Reports++;
            onReport(value);
        }
    }
}
