using System.Diagnostics;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Scripting.Python;
using LocalMcp.Testing;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>
/// A Python folder that moves with a portable project (PLAN 7j): no link is left under
/// <c>cpython\</c>, and a new place clears the scripts' environments and checks uv again.
/// </summary>
public sealed partial class PythonRuntimeTests
{
    private const string MinorLink = "cpython-3.14-windows-x86_64-none";

    /// <summary>A folder next to the data folder, deleted with it.</summary>
    private string Outside(string name) => Path.Combine(Path.GetDirectoryName(_paths.DataDirectory)!, name);

    private string Environments => Path.Combine(Folders.Cache, PythonRuntime.EnvironmentsFolder);

    private PythonPlace Here => PythonPlace.Of(Folders, _machine);

    private static void SkipUnlessWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions are made with cmd's mklink.");

    /// <summary>Makes a junction as uv does: no privilege needed, and its target is an absolute path.</summary>
    private static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output);
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }

    private static string[] LinksUnder(string folder) =>
        [.. new DirectoryInfo(folder).EnumerateFileSystemInfos().Where(e => e.Attributes.HasFlag(FileAttributes.ReparsePoint)).Select(e => e.Name)];

    /// <summary>An install as this version leaves it: files, and a record naming <paramref name="place"/> (null: no place, as before Wave 12).</summary>
    private void InstallAt(PythonPlace? place, string uvVersion = PythonPins.UvVersion)
    {
        InstallFiles(Folders);
        PythonInstallation.Write(Folders, uvVersion, Version, place);
    }

    /// <summary>An environment as uv leaves one in its cache. Those named <c>main-*</c> are the runs' own, removed at every start.</summary>
    private string MakeEnvironment(string name = "saved-script-0123")
    {
        var environment = Path.Combine(Environments, name);
        Directory.CreateDirectory(Path.Combine(environment, "Scripts"));
        File.WriteAllText(Path.Combine(environment, "pyvenv.cfg"), "home = C:\\elsewhere\n");
        return environment;
    }

    // ---- links under cpython\ ----

    [Fact]
    public async Task An_install_leaves_no_link_under_cpython_and_keeps_what_it_pointed_to()
    {
        SkipUnlessWindows();
        using var runtime = Create();
        _runner.OnRun = _ =>
        {
            // What uv python install leaves: the patch version's folder and a minor-version junction to it.
            InstallFiles(Folders);
            Junction(Path.Combine(Folders.CPython, MinorLink), PythonFolder(Version));
            return Outcome(0, string.Empty);
        };

        await runtime.InstallAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Empty(LinksUnder(Folders.CPython));
        Assert.False(Directory.Exists(Path.Combine(Folders.CPython, MinorLink)));
        Assert.True(File.Exists(Path.Combine(PythonFolder(Version), "python.exe")));
    }

    [Fact]
    public async Task A_failed_install_leaves_no_link_either()
    {
        SkipUnlessWindows();
        using var runtime = Create();
        _runner.OnRun = _ =>
        {
            Directory.CreateDirectory(PythonFolder("3.14.2"));
            Junction(Path.Combine(Folders.CPython, MinorLink), PythonFolder("3.14.2"));
            return Outcome(2, "error: no such version\n");
        };

        await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        Assert.Empty(LinksUnder(Folders.CPython));
        Assert.True(Directory.Exists(PythonFolder("3.14.2")));
    }

    [Fact]
    public void A_check_removes_the_links_of_an_existing_install_and_never_their_targets()
    {
        SkipUnlessWindows();
        InstallFiles(Folders);
        var outside = Outside("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        var gone = Outside("gone");
        Directory.CreateDirectory(gone);
        Junction(Path.Combine(Folders.CPython, MinorLink), PythonFolder(Version));
        Junction(Path.Combine(Folders.CPython, "cpython-3.13-windows-x86_64-none"), gone);
        Junction(Path.Combine(Folders.CPython, "elsewhere"), outside);
        Directory.Delete(gone); // as after a move: the junction points nowhere
        Assert.Equal(3, LinksUnder(Folders.CPython).Length);

        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Empty(LinksUnder(Folders.CPython));
        Assert.Equal([Path.GetFileName(PythonFolder(Version))], Directory.GetFileSystemEntries(Folders.CPython).Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(PythonFolder(Version), "python.exe")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task A_folder_or_file_that_is_not_a_link_is_never_deleted()
    {
        InstallFiles(Folders);
        var empty = Path.Combine(Folders.CPython, "cpython-3.14-windows-x86_64-none");
        Directory.CreateDirectory(empty);
        var other = Path.Combine(Folders.CPython, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "file.txt"), "x");
        File.WriteAllText(Path.Combine(Folders.CPython, ".lock"), string.Empty);

        using var runtime = Create();
        await runtime.InstallAsync(TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(empty));
        Assert.True(File.Exists(Path.Combine(other, "file.txt")));
        Assert.True(File.Exists(Path.Combine(Folders.CPython, ".lock")));
        Assert.True(File.Exists(Path.Combine(PythonFolder(Version), "python.exe")));
    }

    // ---- the place in the install record ----

    [Fact]
    public async Task An_install_records_where_it_was_made()
    {
        using var runtime = Create();
        _runner.OnRun = FakeUv;

        await runtime.InstallAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Here, PythonInstallation.Read(Folders).Place);
        var json = JsonNode.Parse(File.ReadAllText(Folders.InstallRecord))!;
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folders.Root)), (string?)json["folder"]);
        Assert.Equal(_machine, (string?)json["machine"]);
        Assert.Empty(_downloader.SignerChecks); // the download checked it
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_install_from_before_the_place_was_recorded_counts_as_this_place(bool hasRecord)
    {
        InstallFiles(Folders);
        if (hasRecord)
        {
            File.WriteAllText(Folders.InstallRecord, """{"schemaVersion": 1, "uv": "0.13.14", "python": "3.14.10"}""");
        }

        // Not a run's own environment, which every start removes.
        var environment = MakeEnvironment("other-script-89ab");

        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Empty(_downloader.SignerChecks);
        Assert.Empty(_downloader.Targets);
        Assert.True(Directory.Exists(environment));
        var installed = PythonInstallation.Read(Folders);
        Assert.Equal(Here, installed.Place);
        Assert.Equal(PythonInstallation.UnrecordedUvVersion, installed.UvVersion);
        Assert.Equal(hasRecord ? "3.14.10" : null, installed.RecordedPython);
    }

    [Fact]
    public void Nothing_is_written_while_nothing_is_installed()
    {
        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.NotInstalled, runtime.Status.State);
        Assert.False(File.Exists(Folders.InstallRecord));
    }

    [Fact]
    public void The_same_place_is_not_checked_again()
    {
        InstallAt(Here with { Folder = Here.Folder.ToUpperInvariant() });
        var environment = MakeEnvironment("other-script-89ab");

        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Empty(_downloader.SignerChecks);
        Assert.True(Directory.Exists(environment));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_new_folder_or_machine_clears_the_environments_checks_uv_and_is_recorded(bool otherFolder, bool otherMachine)
    {
        InstallAt(new PythonPlace(otherFolder ? Path.Combine(Outside("before the move"), "python") : Here.Folder, otherMachine ? "fedcba9876543210" : _machine));
        MakeEnvironment();
        MakeEnvironment("other-script-89ab");
        var archive = Path.Combine(Folders.Cache, "archive-v0", "abc");
        Directory.CreateDirectory(archive);
        File.WriteAllText(Path.Combine(archive, "six.py"), "x");

        using (var runtime = Create())
        {
            Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
            Assert.Null(runtime.Status.Problem);
            Assert.Equal([Folders.UvExe], _downloader.SignerChecks);
            Assert.False(Directory.Exists(Environments));
            Assert.True(File.Exists(Path.Combine(archive, "six.py"))); // the packages stay cached
            var installed = PythonInstallation.Read(Folders);
            Assert.Equal(Here, installed.Place);
            Assert.Equal((PythonPins.UvVersion, Version), (installed.UvVersion, installed.RecordedPython));
            Assert.Empty(_downloader.Targets);

            await runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken);
            Assert.Equal(Folders.UvExe, Assert.Single(_runner.Specs).Executable);
        }

        // The next start is in the recorded place.
        var later = MakeEnvironment("other-script-89ab");
        using var again = Create();
        Assert.Equal(PythonRuntimeState.Ready, again.Status.State);
        Assert.Single(_downloader.SignerChecks);
        Assert.True(Directory.Exists(later));
    }

    [Fact]
    public void Clearing_the_environments_does_not_follow_links()
    {
        SkipUnlessWindows();
        InstallAt(Here with { Machine = "fedcba9876543210" });
        var outside = Outside("outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        Junction(Path.Combine(MakeEnvironment(), "Lib"), outside);

        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.False(Directory.Exists(Environments));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task A_uv_that_fails_the_check_in_a_new_place_is_not_ready_and_says_why()
    {
        var before = new PythonPlace(Path.Combine(Outside("before the move"), "python"), _machine);
        InstallAt(before);
        File.WriteAllText(Folders.UvExe, "changed");
        MakeEnvironment();
        _downloader.SignerProblem = "uv.exe has no Authenticode signature. It was not started.";
        var ct = TestContext.Current.CancellationToken;

        using (var runtime = Create())
        {
            var status = runtime.Status;
            Assert.Equal(PythonRuntimeState.Failed, status.State);
            Assert.Contains("uv.exe has no Authenticode signature.", status.Problem, StringComparison.Ordinal);
            Assert.Contains("Repair", status.Problem, StringComparison.Ordinal);
            Assert.Equal(Version, status.PythonVersion);
            Assert.False(Directory.Exists(Environments));
            Assert.Equal(before, PythonInstallation.Read(Folders).Place); // not accepted, so asked again next time

            var run = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), ct));
            Assert.Equal(ErrorCode.Usage, run.Code);

            // Clearing the cache does not start the uv that failed.
            Directory.CreateDirectory(Path.Combine(Folders.Cache, "archive-v0", "abc"));
            await runtime.ClearCacheAsync(ct);
            Assert.False(Directory.Exists(Folders.Cache));
            Assert.Empty(_runner.Specs);
        }

        // The same after a restart, and installing again replaces uv without ever running the old one.
        using var again = Create();
        Assert.Equal(PythonRuntimeState.Failed, again.Status.State);
        Assert.Equal(2, _downloader.SignerChecks.Count);
        _runner.OnRun = spec =>
        {
            Assert.Equal("changed", File.ReadAllText(Folders.UvExe));
            return FakeUv(spec);
        };

        await again.InstallAsync(ct);

        Assert.Equal(PythonRuntimeState.Ready, again.Status.State);
        Assert.Null(again.Status.Problem);
        Assert.Equal([Folders.StagedUvExe], _downloader.Targets);
        Assert.Equal(Folders.StagedUvExe, Assert.Single(_runner.Specs).Executable);
        Assert.Equal("uv", File.ReadAllText(Folders.UvExe));
        Assert.False(Directory.Exists(Folders.UvStaging));
        Assert.Equal(Here, PythonInstallation.Read(Folders).Place);

        _runner.OnRun = _ => Outcome(0, string.Empty);
        await again.RunAsync(Request(), new FakeScriptHost(), ct);
        Assert.Equal(Folders.UvExe, _runner.Specs[^1].Executable);
    }

    [Fact]
    public async Task A_failed_reinstall_of_a_uv_that_failed_the_check_does_not_call_the_old_install_intact()
    {
        InstallAt(Here with { Machine = "fedcba9876543210" });
        _downloader.SignerProblem = "uv.exe was changed after it was signed. It was not started.";
        using var runtime = Create();
        _downloader.Failure = new LocalMcpException(ErrorCode.ConnectionFailed, "uv could not be downloaded from GitHub: offline");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal("uv could not be downloaded from GitHub: offline", ex.Message);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        Assert.DoesNotContain("intact", runtime.Status.Problem, StringComparison.Ordinal);

        // Still distrusted: a new runtime checks again.
        using var again = Create();
        Assert.Equal(PythonRuntimeState.Failed, again.Status.State);
        Assert.Contains("was changed after it was signed", again.Status.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_reinstall_stays_failed()
    {
        InstallAt(Here with { Machine = "fedcba9876543210" });
        _downloader.SignerProblem = "uv.exe has no Authenticode signature. It was not started.";
        using var runtime = Create();
        using var cts = new CancellationTokenSource();
        _downloader.OnDownload = () => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.InstallAsync(cts.Token));

        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        Assert.Contains("no Authenticode signature", runtime.Status.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repair_replaces_a_uv_that_failed_the_check()
    {
        InstallAt(Here with { Machine = "fedcba9876543210" });
        _downloader.SignerProblem = "uv.exe has no Authenticode signature. It was not started.";
        using var runtime = Create();
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        _runner.OnRun = FakeUv;

        await runtime.RepairAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Equal([Folders.UvExe], _downloader.Targets);
        Assert.Equal(Here, PythonInstallation.Read(Folders).Place);
        Assert.Single(_downloader.SignerChecks);
    }

    [Fact]
    public async Task An_older_uv_in_a_new_place_waits_for_its_update_and_is_never_run()
    {
        var before = new PythonPlace(Path.Combine(Outside("before the move"), "python"), _machine);
        InstallOld("0.0.1", "3.14.2");
        PythonInstallation.Write(Folders, "0.0.1", "3.14.2", before);
        MakeEnvironment();
        var ct = TestContext.Current.CancellationToken;

        using var runtime = Create();

        // The pinned signer is the pinned uv's, so the older one is not judged by it.
        Assert.Equal(PythonRuntimeState.UpdateNeeded, runtime.Status.State);
        Assert.Empty(_downloader.SignerChecks);
        Assert.False(Directory.Exists(Environments));
        Assert.Equal(before, PythonInstallation.Read(Folders).Place);

        Directory.CreateDirectory(Path.Combine(Folders.Cache, "archive-v0"));
        await runtime.ClearCacheAsync(ct);
        Assert.Empty(_runner.Specs);
        Assert.False(Directory.Exists(Folders.Cache));

        _runner.OnRun = spec =>
        {
            // The uv in place is started only once it is the new one.
            Assert.True(spec.Executable == Folders.StagedUvExe || File.ReadAllText(Folders.UvExe) == "uv", spec.Executable);
            return FakeUv(spec);
        };
        await runtime.InstallAsync(ct);

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Equal(Folders.StagedUvExe, _runner.Specs[0].Executable);
        Assert.Equal("uv", File.ReadAllText(Folders.UvExe));
        var installed = PythonInstallation.Read(Folders);
        Assert.Equal(Here, installed.Place);
        Assert.Equal([Version], installed.PythonVersions);
    }

    [Fact]
    public void A_moved_folder_without_uv_is_just_not_installed()
    {
        Directory.CreateDirectory(PythonFolder(Version));
        File.WriteAllText(Path.Combine(PythonFolder(Version), "python.exe"), "python");
        PythonInstallation.Write(Folders, PythonPins.UvVersion, Version, Here with { Machine = "fedcba9876543210" });
        MakeEnvironment();

        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.NotInstalled, runtime.Status.State);
        Assert.Empty(_downloader.SignerChecks);
        Assert.False(Directory.Exists(Environments));
    }
}
