using System.IO;
using LocalMcp.App.Composition;
using LocalMcp.App.Shell;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.App.Tests.Shell;

/// <summary>
/// The decisions of a portable copy's start (PLAN 7j): a writable folder, the lock, the project
/// file and its versions. The file system and the message boxes are fakes here; the real ones
/// are in <see cref="ProjectFolderTests"/> and at the end of this class.
/// </summary>
public sealed class ProjectStartupStepTests : IDisposable
{
    private const string Version = "0.10.0";

    private static readonly ProjectLockOwner Me = new("PC-HERE", @"CORP\anna");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-mcp-tests", Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly FakeFolder _folder = new();
    private readonly FakePrompt _prompt = new();

    public ProjectStartupStepTests() => _paths = AppPaths.ForPortable(_root, "0123456789abcdef");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string ProjectDirectory => _paths.ProjectDirectory!;

    private ProjectStartupStep NewStep(IProjectStore store, AppPaths? paths = null) =>
        new(paths ?? _paths, store, _folder, _prompt, Me, Version);

    [Fact]
    public void It_is_the_first_step()
    {
        using var step = NewStep(FakeProjectStore.Named("Sales"));

        Assert.Equal(100, step.Order);
    }

    [Theory]
    [InlineData(@"C:\Users\anna\AppData\Local\Temp\Rar$EXa1234.5678\LocalMcp", @"C:\Users\anna\AppData\Local\Temp\", true)]
    [InlineData(@"C:\Users\anna\AppData\Local\Temp\LocalMcp", @"c:\users\ANNA\appdata\local\temp", true)]
    [InlineData(@"C:\Users\anna\AppData\Local\Temp", @"C:\Users\anna\AppData\Local\Temp", false)]
    [InlineData(@"C:\Users\anna\AppData\Local\Temporary\LocalMcp", @"C:\Users\anna\AppData\Local\Temp", false)]
    [InlineData(@"D:\Tools\LocalMcp", @"C:\Users\anna\AppData\Local\Temp", false)]
    [InlineData(@"D:\Tools\LocalMcp", "", false)]
    [InlineData(@"D:\Tools\LocalMcp", "Temp", false)]
    public void A_folder_is_temporary_only_below_a_temporary_folder(string folder, string temp, bool expected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");

        Assert.Equal(expected, ProjectStartupStep.IsInside(folder, temp));
    }

    [Fact]
    public void A_copy_in_a_temporary_folder_is_refused_before_anything_is_touched()
    {
        var store = new FakeProjectStore();
        using var step = new ProjectStartupStep(_paths, store, _folder, _prompt, Me, Version, [@"Q:\nowhere", Path.GetTempPath()]);

        Assert.False(step.Run());

        Assert.Empty(_folder.Calls);
        Assert.False(step.HoldsLock);
        var shown = Assert.Single(_prompt.Shown);
        Assert.Contains(_root, shown, StringComparison.Ordinal);
        Assert.Contains("zip", shown, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_real_step_knows_the_temporary_folders_of_this_account()
    {
        Assert.Contains(ProjectStartupStep.TemporaryFolders(), temp => ProjectStartupStep.IsInside(Path.Combine(Path.GetTempPath(), "x"), temp));
    }

    [Fact]
    public async Task An_installed_copy_is_not_checked_at_all()
    {
        var store = new FakeProjectStore();
        using var step = NewStep(store, AppPaths.ForTemp());

        Assert.True(await step.RunAsync(TestContext.Current.CancellationToken));

        Assert.Empty(_folder.Calls);
        Assert.Empty(_prompt.Shown);
        Assert.False(step.HoldsLock);
    }

    [Fact]
    public void A_good_project_is_locked_and_marked_as_opened_by_this_version()
    {
        var store = FakeProjectStore.Named("Sales");
        using var step = NewStep(store);

        Assert.True(step.Run());

        Assert.Equal([$"probe {ProjectDirectory}", $@"lock {ProjectDirectory}\project.lock as CORP\anna on PC-HERE"], _folder.Calls);
        Assert.Empty(_prompt.Shown);
        Assert.True(step.HoldsLock);
        Assert.Equal(Version, store.Current!.LastOpenedBy);
    }

    [Fact]
    public void The_lock_is_held_until_the_step_is_disposed_with_the_host()
    {
        var step = NewStep(FakeProjectStore.Named("Sales"));
        Assert.True(step.Run());
        Assert.Equal(0, _folder.Released);

        // Running again (nobody does) neither locks twice nor asks anything.
        Assert.True(step.Run());
        Assert.Equal(2, _folder.Calls.Count);

        step.Dispose();
        step.Dispose();

        Assert.Equal(1, _folder.Released);
        Assert.False(step.HoldsLock);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_folder_that_cannot_be_written_ends_the_start_with_the_reason(bool accessDenied)
    {
        _folder.ProbeFailure = accessDenied
            ? new UnauthorizedAccessException("Access to the path is denied.")
            : new IOException("The media is write protected.");
        var store = FakeProjectStore.Named("Sales");
        using var step = NewStep(store);

        Assert.False(step.Run());

        var message = Assert.Single(_prompt.Errors);
        Assert.Contains("cannot write to its project folder", message, StringComparison.Ordinal);
        Assert.Contains(ProjectDirectory, message, StringComparison.Ordinal);
        Assert.Contains(_folder.ProbeFailure.Message, message, StringComparison.Ordinal);
        Assert.Contains("unpack the zip first", message, StringComparison.Ordinal);

        // Nothing else was tried: no lock, and the project file was not touched.
        Assert.Single(_folder.Calls);
        Assert.False(step.HoldsLock);
        Assert.Null(store.Current!.LastOpenedBy);
    }

    [Fact]
    public void A_project_open_on_another_computer_is_refused_with_the_computer_and_the_user()
    {
        _folder.HeldBy = new ProjectLockOwner("PC-THERE", @"CORP\ben");
        _folder.IsHeld = true;
        var store = new CountingStore(FakeProjectStore.Named("Sales"));
        using var step = NewStep(store);

        Assert.False(step.Run());

        var message = Assert.Single(_prompt.Errors);
        Assert.Contains(@"CORP\ben has it open on the computer PC-THERE", message, StringComparison.Ordinal);
        Assert.Contains(ProjectDirectory, message, StringComparison.Ordinal);
        Assert.Empty(_prompt.Warnings);
        Assert.False(step.HoldsLock);

        // The project file is not even read (reading completes a new one) while someone else has the project.
        Assert.Equal(0, store.Reads);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public void A_held_lock_that_names_nobody_is_still_refused()
    {
        _folder.IsHeld = true;
        using var step = NewStep(FakeProjectStore.Named("Sales"));

        Assert.False(step.Run());

        var message = Assert.Single(_prompt.Errors);
        Assert.Contains("already open on another computer or by another Windows user", message, StringComparison.Ordinal);
        Assert.False(step.HoldsLock);
    }

    [Fact]
    public void A_lock_file_that_cannot_be_written_is_a_folder_that_cannot_be_written()
    {
        _folder.LockFailure = new UnauthorizedAccessException("Access to the path 'project.lock' is denied.");
        using var step = NewStep(FakeProjectStore.Named("Sales"));

        Assert.False(step.Run());

        Assert.Contains("cannot write to its project folder", Assert.Single(_prompt.Errors), StringComparison.Ordinal);
        Assert.False(step.HoldsLock);
    }

    [Fact]
    public void A_project_file_that_cannot_be_used_is_shown_and_the_lock_is_let_go()
    {
        var store = new CountingStore(FakeProjectStore.Named("Sales"))
        {
            ReadFailure = new LocalMcpException(ErrorCode.Usage, "The project file 'project.json' has format 7, and this version of local-mcp reads formats up to 1."),
        };
        using var step = NewStep(store);

        Assert.False(step.Run());

        var message = Assert.Single(_prompt.Errors);
        Assert.StartsWith("local-mcp could not open the project.", message, StringComparison.Ordinal);
        Assert.Contains("has format 7", message, StringComparison.Ordinal);
        Assert.Equal(1, _folder.Released);
        Assert.False(step.HoldsLock);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public void A_project_file_that_cannot_be_saved_is_shown_too()
    {
        var store = new CountingStore(FakeProjectStore.Named("Sales"))
        {
            WriteFailure = new LocalMcpException(ErrorCode.Usage, "The project file 'project.json' could not be saved: disk full"),
        };
        using var step = NewStep(store);

        Assert.False(step.Run());

        Assert.Contains("could not be saved: disk full", Assert.Single(_prompt.Errors), StringComparison.Ordinal);
        Assert.Equal(1, _folder.Released);
    }

    [Theory]
    [InlineData("0.10.0")]
    [InlineData("0.9.0")]
    [InlineData("0.10.0-beta.3")]
    [InlineData("something else")]
    [InlineData(null)]
    public void A_project_last_opened_by_this_or_an_older_version_opens_without_a_question(string? lastOpenedBy)
    {
        var store = new FakeProjectStore(new ProjectInfo { Id = Guid.NewGuid(), Name = "Sales", LastOpenedBy = lastOpenedBy });
        using var step = NewStep(store);

        Assert.True(step.Run());

        Assert.Empty(_prompt.Shown);
        Assert.Equal(Version, store.Current!.LastOpenedBy);
    }

    [Fact]
    public void A_project_last_opened_by_a_newer_version_warns_and_opens_when_the_user_continues()
    {
        var store = new FakeProjectStore(new ProjectInfo { Id = Guid.NewGuid(), Name = "Sales", LastOpenedBy = "0.11.2" });
        _prompt.Continue = true;
        using var step = NewStep(store);

        Assert.True(step.Run());

        var warning = Assert.Single(_prompt.Warnings);
        Assert.Contains("\"Sales\" was last opened with local-mcp 0.11.2, which is newer than this copy (0.10.0)", warning, StringComparison.Ordinal);
        Assert.Empty(_prompt.Errors);
        Assert.True(step.HoldsLock);
        Assert.Equal(Version, store.Current!.LastOpenedBy);
    }

    [Fact]
    public void Declining_the_newer_version_warning_ends_the_start_and_leaves_the_project_as_it_was()
    {
        var store = new FakeProjectStore(new ProjectInfo { Id = Guid.NewGuid(), Name = "Sales", LastOpenedBy = "0.11.2" });
        _prompt.Continue = false;
        using var step = NewStep(store);

        Assert.False(step.Run());

        Assert.Single(_prompt.Warnings);
        Assert.Empty(_prompt.Errors);
        Assert.Equal("0.11.2", store.Current!.LastOpenedBy);
        Assert.Equal(1, _folder.Released);
        Assert.False(step.HoldsLock);
    }

    [Fact]
    public void The_messages_are_in_finnish_in_a_finnish_ui()
    {
        using var _ = UiCulture.Use("fi-FI");
        _folder.HeldBy = new ProjectLockOwner("PC-THERE", @"CORP\ben");
        _folder.IsHeld = true;
        using var step = NewStep(FakeProjectStore.Named("Myynti"));

        Assert.False(step.Run());

        Assert.StartsWith(@"Tämä projekti on jo auki: käyttäjä CORP\ben on avannut sen tietokoneessa PC-THERE.", Assert.Single(_prompt.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public void On_the_real_file_system_a_fresh_project_is_completed_locked_and_refused_to_a_second_opener()
    {
        // A freshly unpacked release zip: project\project.json exists and is empty.
        Directory.CreateDirectory(ProjectDirectory);
        File.WriteAllText(_paths.ProjectFilePath!, string.Empty);
        var lockFile = Path.Combine(ProjectDirectory, PortableLayout.LockFile);

        using (var first = new ProjectStartupStep(_paths, new ProjectStore(_paths), new ProjectFolder(), _prompt, new ProjectLockOwner("PC-THERE", @"CORP\ben"), Version))
        {
            Assert.True(first.Run());
            Assert.Empty(_prompt.Shown);
            Assert.True(File.Exists(lockFile));
            var saved = File.ReadAllText(_paths.ProjectFilePath!);
            Assert.Contains("\"last_opened_by\": \"0.10.0\"", saved, StringComparison.Ordinal);

            // The same folder opened from a second computer: its own process, its own store.
            using var second = new ProjectStartupStep(_paths, new ProjectStore(_paths), new ProjectFolder(), _prompt, Me, "0.9.0");
            Assert.False(second.Run());
            Assert.Contains(@"CORP\ben has it open on the computer PC-THERE", Assert.Single(_prompt.Errors), StringComparison.Ordinal);
            Assert.Equal(saved, File.ReadAllText(_paths.ProjectFilePath!));
            Assert.True(File.Exists(lockFile));
        }

        // The first one closed: the folder holds nothing but the project again, and opens.
        Assert.False(File.Exists(lockFile));
        Assert.DoesNotContain(Directory.EnumerateFiles(ProjectDirectory), f => f.EndsWith(".tmp", StringComparison.Ordinal));
        using var next = new ProjectStartupStep(_paths, new ProjectStore(_paths), new ProjectFolder(), _prompt, Me, Version);
        Assert.True(next.Run());
    }

    [Fact]
    public void On_the_real_file_system_a_project_of_a_newer_format_is_refused_and_left_unchanged()
    {
        Directory.CreateDirectory(ProjectDirectory);
        const string Newer = "{ \"format\": 99, \"id\": \"6a1f6f0e-52a8-4f0c-9d55-6f2f5f0f7a11\", \"name\": \"Sales\" }";
        File.WriteAllText(_paths.ProjectFilePath!, Newer);

        using var step = new ProjectStartupStep(_paths, new ProjectStore(_paths), new ProjectFolder(), _prompt, Me, Version);

        Assert.False(step.Run());

        Assert.Contains("has format 99", Assert.Single(_prompt.Errors), StringComparison.Ordinal);
        Assert.Equal(Newer, File.ReadAllText(_paths.ProjectFilePath!));
        Assert.False(File.Exists(Path.Combine(ProjectDirectory, PortableLayout.LockFile)));
    }

    [Fact]
    public void The_app_host_registers_the_step_and_it_opens_a_portable_project()
    {
        // The registered step is the real one, which refuses a copy in a temporary folder, so
        // this project is next to the test's own files.
        var root = Path.Combine(AppContext.BaseDirectory, "portable-roots", Guid.NewGuid().ToString("N"));
        Assert.SkipWhen(
            ProjectStartupStep.TemporaryFolders().Any(temp => ProjectStartupStep.IsInside(root, temp)),
            "The test output is in a temporary folder.");
        var paths = AppPaths.ForPortable(root, "0123456789abcdef");
        var projectDirectory = paths.ProjectDirectory!;
        try
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllText(paths.ProjectFilePath!, string.Empty);
            var runKey = new FakeRunKey();
            using (var host = AppComposition.BuildHost([], s =>
            {
                s.AddSingleton(paths);
                s.AddSingleton<IRunKey>(runKey);
                s.AddSingleton<IStartupPrompt>(_prompt);
            }))
            {
                var step = Assert.Single(host.Services.GetServices<IStartupStep>().OfType<ProjectStartupStep>());

                Assert.True(step.Run());

                Assert.True(step.HoldsLock);
                Assert.Empty(_prompt.Shown);
                var project = host.Services.GetRequiredService<IProjectStore>().Current!;
                Assert.Equal(AppVersion.Current, project.LastOpenedBy);
                Assert.Equal(Path.GetFileName(root), project.Name);
                Assert.Equal(ProjectLockOwner.Current(), ProjectFolder.ReadOwner(Path.Combine(projectDirectory, PortableLayout.LockFile))! with { Since = null });
            }

            // Disposing the host is the end of the process as far as the lock goes.
            Assert.False(File.Exists(Path.Combine(projectDirectory, PortableLayout.LockFile)));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void The_registered_step_refuses_a_copy_in_a_temporary_folder()
    {
        Directory.CreateDirectory(ProjectDirectory);
        File.WriteAllText(_paths.ProjectFilePath!, string.Empty);
        using var host = AppComposition.BuildHost([], s =>
        {
            s.AddSingleton(_paths);
            s.AddSingleton<IRunKey>(new FakeRunKey());
            s.AddSingleton<IStartupPrompt>(_prompt);
        });
        var step = Assert.Single(host.Services.GetServices<IStartupStep>().OfType<ProjectStartupStep>());

        Assert.False(step.Run());

        Assert.False(step.HoldsLock);
        Assert.Contains(_root, Assert.Single(_prompt.Shown), StringComparison.Ordinal);
        Assert.Equal(string.Empty, File.ReadAllText(_paths.ProjectFilePath!));
        Assert.Equal([PortableLayout.ProjectFile], Directory.EnumerateFileSystemEntries(ProjectDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public void The_app_host_of_an_installed_copy_has_the_step_and_it_does_nothing()
    {
        var paths = AppPaths.ForTemp();
        using var host = AppComposition.BuildHost([], s =>
        {
            s.AddSingleton(paths);
            s.AddSingleton<IRunKey>(new FakeRunKey());
            s.AddSingleton<IStartupPrompt>(_prompt);
        });

        var step = Assert.Single(host.Services.GetServices<IStartupStep>().OfType<ProjectStartupStep>());

        Assert.True(step.Run());
        Assert.False(step.HoldsLock);
        Assert.Empty(_prompt.Shown);
    }

    private sealed class FakeFolder : IProjectFolder
    {
        public List<string> Calls { get; } = [];

        public Exception? ProbeFailure { get; set; }

        public Exception? LockFailure { get; set; }

        public bool IsHeld { get; set; }

        public ProjectLockOwner? HeldBy { get; set; }

        public int Released { get; private set; }

        public void ProbeWritable(string projectDirectory)
        {
            Calls.Add($"probe {projectDirectory}");
            if (ProbeFailure is not null)
            {
                throw ProbeFailure;
            }
        }

        public ProjectLockAttempt TryLock(string lockFile, ProjectLockOwner owner)
        {
            Calls.Add($"lock {lockFile} as {owner.User} on {owner.Computer}");
            if (LockFailure is not null)
            {
                throw LockFailure;
            }

            return IsHeld ? new ProjectLockAttempt(null, HeldBy) : new ProjectLockAttempt(new Releaser(this), null);
        }

        private sealed class Releaser(FakeFolder folder) : IDisposable
        {
            public void Dispose() => folder.Released++;
        }
    }

    private sealed class FakePrompt : IStartupPrompt
    {
        public List<string> Errors { get; } = [];

        public List<string> Warnings { get; } = [];

        public IEnumerable<string> Shown => Errors.Concat(Warnings);

        public bool Continue { get; set; }

        public void ShowError(string message) => Errors.Add(message);

        public bool ConfirmWarning(string message)
        {
            Warnings.Add(message);
            return Continue;
        }
    }

    /// <summary>Counts what the step does to the store, and fails on demand as the real store does.</summary>
    private sealed class CountingStore(FakeProjectStore inner) : IProjectStore
    {
        public int Reads { get; private set; }

        public int Writes { get; private set; }

        public LocalMcpException? ReadFailure { get; init; }

        public LocalMcpException? WriteFailure { get; init; }

        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public ProjectInfo? Current
        {
            get
            {
                Reads++;
                return ReadFailure is null ? inner.Current : throw ReadFailure;
            }
        }

        public void Rename(string name) => inner.Rename(name);

        public void MarkOpened(string appVersion)
        {
            if (WriteFailure is not null)
            {
                throw WriteFailure;
            }

            Writes++;
            inner.MarkOpened(appVersion);
        }
    }
}
