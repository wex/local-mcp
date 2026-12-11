using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Engine;
using LocalMcp.Scripting.Python;
using LocalMcp.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>
/// The real uv and CPython, downloaded into a temporary <see cref="AppPaths"/> (about 80 MB, so
/// opt-in: set <c>LOCALMCP_PYTHON_TESTS=1</c>). Timings go to the test output and, when
/// <c>LOCALMCP_PYTHON_TESTS_LOG</c> names a file, to that file.
/// </summary>
public sealed class RealPythonFixture : IAsyncLifetime
{
    public const string OptIn = "LOCALMCP_PYTHON_TESTS";

    public static bool Enabled => OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(OptIn) == "1";

    internal AppPaths Paths { get; } = AppPaths.ForTemp();

    internal InMemoryPythonSettings Settings { get; } = new(new PythonSettings { Enabled = true, Timeout = TimeSpan.FromMinutes(5) });

    internal FakeBridgeFactory Bridges { get; private set; } = null!;

    internal PythonRuntime Runtime { get; private set; } = null!;

    public TimeSpan InstallTime { get; private set; }

    public IReadOnlyList<string> NewFilesInUserBin { get; private set; } = [];

    public bool RegisteredHere { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (!Enabled || !OperatingSystem.IsWindows())
        {
            return;
        }

        var module = Path.Combine(Paths.DataDirectory, "fake-module");
        FakeBridgeFactory.WriteModule(module);
        Bridges = new FakeBridgeFactory { ModuleDirectory = module };
        Runtime = new PythonRuntime(Settings, Paths, UvDownloader.CreateDefault(), () => Bridges, new JobProcessRunner(TimeProvider.System), PythonEnvironment.SystemProxy, NullLogger<PythonRuntime>.Instance);
        var started = DateTime.UtcNow.AddSeconds(-1);
        var watch = Stopwatch.StartNew();
        await Runtime.InstallAsync(CancellationToken.None);
        InstallTime = watch.Elapsed;

        // uv python install would otherwise add python3.14.exe to ~\.local\bin and register the
        // install under HKCU\Software\Python (PEP 514); --no-bin and --no-registry prevent both.
        var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        NewFilesInUserBin = Directory.Exists(bin) ? [.. Directory.GetFiles(bin).Where(f => File.GetLastWriteTimeUtc(f) >= started)] : [];
        RegisteredHere = RegisteredUnder(Paths.DataDirectory);
        Log($"install (download uv, check, uv python install): {InstallTime.TotalSeconds:0.0} s, Python {Runtime.Status.PythonVersion}");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool RegisteredUnder(string root)
    {
        using var astral = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Python\Astral");
        foreach (var name in astral?.GetSubKeyNames() ?? [])
        {
            using var key = astral!.OpenSubKey(name + @"\InstallPath");
            if ((key?.GetValue(null) as string)?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }
        }

        return false;
    }

    public ValueTask DisposeAsync()
    {
        if (Enabled && OperatingSystem.IsWindows())
        {
            Runtime.Dispose();
        }

        var root = Path.GetDirectoryName(Paths.DataDirectory)!;
        for (var attempt = 0; attempt < 5 && Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }

        return ValueTask.CompletedTask;
    }

    public static void Log(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("LOCALMCP_PYTHON_TESTS_LOG") is { Length: > 0 } file)
        {
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }
}

public sealed class RealPythonTests(RealPythonFixture fixture) : IClassFixture<RealPythonFixture>
{
    private static void SkipUnlessEnabled() =>
        Assert.SkipUnless(RealPythonFixture.Enabled, $"Set {RealPythonFixture.OptIn}=1 to download uv and CPython and run real Python.");

    private const string Script = """
        # /// script
        # dependencies = ["six==1.17.0"]
        # ///
        import os, sys
        import six
        import localmcp
        print("hello from", sys.version.split()[0], "ä")
        localmcp.output({
            "six": six.__version__,
            "python": sys.version.split()[0],
            "args": localmcp.args,
            "cwd": os.getcwd(),
            "env": sorted(os.environ.keys()),
            "safe_path": sys.flags.safe_path,
            "executable": sys.executable,
        })
        """;

    [Fact]
    public async Task Installs_and_runs_a_script_with_a_dependency()
    {
        SkipUnlessEnabled();
        var ct = TestContext.Current.CancellationToken;
        var runtime = fixture.Runtime;
        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.StartsWith("3.14.", runtime.Status.PythonVersion, StringComparison.Ordinal);
        Assert.True(File.Exists(runtime.Folders.UvExe));
        Assert.Empty(Directory.Exists(runtime.Folders.Bin) ? Directory.GetFileSystemEntries(runtime.Folders.Bin) : []);
        Assert.Empty(fixture.NewFilesInUserBin);
        Assert.False(fixture.RegisteredHere);

        Environment.SetEnvironmentVariable("LOCALMCP_TEST_SECRET", "do-not-leak");
        try
        {
            var watch = Stopwatch.StartNew();
            var first = await runtime.RunAsync(new PythonRunRequest(Script, [JsonValue.Create(42)], TimeSpan.FromMinutes(5)), new FakeScriptHost(), ct);
            var firstTime = watch.Elapsed;
            watch.Restart();
            var second = await runtime.RunAsync(new PythonRunRequest(Script, [JsonValue.Create(43)], TimeSpan.FromMinutes(5)), new FakeScriptHost(), ct);
            var secondTime = watch.Elapsed;
            RealPythonFixture.Log($"first run with six (installs it): {firstTime.TotalSeconds:0.00} s (reported {first.ElapsedMs} ms); warm run: {secondTime.TotalSeconds:0.00} s (reported {second.ElapsedMs} ms)");
            RealPythonFixture.Log("first console:\n" + first.Console);
            RealPythonFixture.Log("second console:\n" + second.Console);
            foreach (var directory in Directory.GetDirectories(runtime.Folders.Cache))
            {
                RealPythonFixture.Log($"cache {Path.GetFileName(directory)}: {string.Join(", ", Directory.GetFileSystemEntries(directory).Select(Path.GetFileName))}");
            }

            Assert.Equal(0, first.ExitCode);
            Assert.True(first.PackagesInstalled, first.Console);
            Assert.False(second.PackagesInstalled, second.Console);
            Assert.Contains("hello from 3.14.", first.Console, StringComparison.Ordinal);
            Assert.Contains("ä", first.Console, StringComparison.Ordinal);
            Assert.Equal(runtime.Status.PythonVersion, first.PythonVersion);

            var output = Assert.IsType<JsonObject>(first.Output);
            Assert.Equal("1.17.0", (string?)output["six"]);
            Assert.Equal(first.PythonVersion, (string?)output["python"]);
            Assert.Equal("[42]", output["args"]!.ToJsonString());
            Assert.True((bool)output["safe_path"]!);
            Assert.StartsWith(runtime.Folders.Runs, (string?)output["cwd"], StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(runtime.Folders.Cache, (string?)output["executable"], StringComparison.OrdinalIgnoreCase);
            var env = output["env"]!.AsArray().Select(n => (string)n!).ToList();
            RealPythonFixture.Log("environment seen by Python: " + string.Join(", ", env));
            Assert.DoesNotContain("LOCALMCP_TEST_SECRET", env);
            Assert.Contains("LOCALMCP_PIPE", env);
            Assert.Contains("LOCALMCP_TOKEN", env);
            Assert.Equal("[43]", second.Output!["args"]!.ToJsonString());

            Assert.Empty(Directory.GetDirectories(runtime.Folders.Runs));
            Assert.Empty(Directory.Exists(runtime.Folders.Bin) ? Directory.GetFileSystemEntries(runtime.Folders.Bin) : []);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALMCP_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task A_traceback_is_SCRIPT_ERROR()
    {
        SkipUnlessEnabled();
        var source = "print('before')\nraise ValueError('boom')\n";

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runtime.RunAsync(new PythonRunRequest(source, [], TimeSpan.FromMinutes(1)), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ScriptError, ex.Code);
        Assert.Contains("ValueError: boom", ex.Message, StringComparison.Ordinal);
        Assert.Contains("before", ScriptFailure.ReadConsole(ex)!.Value.Console, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_package_that_does_not_exist_is_SCRIPT_ERROR_with_uvs_reason()
    {
        SkipUnlessEnabled();
        var source = "# /// script\n# dependencies = ['local-mcp-no-such-package-0d7f2c']\n# ///\nprint(1)\n";

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runtime.RunAsync(new PythonRunRequest(source, [], TimeSpan.FromMinutes(2)), new FakeScriptHost(), TestContext.Current.CancellationToken));

        RealPythonFixture.Log("unknown package: " + ex.Message);
        Assert.Equal(ErrorCode.ScriptError, ex.Code);
        Assert.Contains("local-mcp-no-such-package-0d7f2c", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_time_cap_kills_the_run()
    {
        SkipUnlessEnabled();
        var source = "import time, subprocess, sys\nsubprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])\nprint('sleeping', flush=True)\ntime.sleep(60)\n";
        var watch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runtime.RunAsync(new PythonRunRequest(source, [], TimeSpan.FromSeconds(3)), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(20));
        Assert.Contains("sleeping", ScriptFailure.ReadConsole(ex)!.Value.Console, StringComparison.Ordinal);
        Assert.Empty(PythonProcessesUnder(fixture.Runtime.Folders.Root));
    }

    [Fact]
    public async Task The_memory_cap_is_LIMIT_EXCEEDED()
    {
        SkipUnlessEnabled();
        await fixture.Settings.SaveAsync(fixture.Settings.Current with { MemoryLimitBytes = 256L * 1024 * 1024 }, TestContext.Current.CancellationToken);
        try
        {
            var source = "data = bytearray(1024 * 1024 * 1024)\nprint(len(data))\n";

            var ex = await Assert.ThrowsAsync<LocalMcpException>(() => fixture.Runtime.RunAsync(new PythonRunRequest(source, [], TimeSpan.FromMinutes(1)), new FakeScriptHost(), TestContext.Current.CancellationToken));

            Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
            Assert.Contains("256 MiB", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            await fixture.Settings.SaveAsync(fixture.Settings.Current with { MemoryLimitBytes = PythonSettings.DefaultMemoryLimitBytes }, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Cancelling_kills_the_run()
    {
        SkipUnlessEnabled();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var source = "import time\ntime.sleep(60)\n";

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Runtime.RunAsync(new PythonRunRequest(source, [], TimeSpan.FromMinutes(1)), new FakeScriptHost(), cts.Token));

        Assert.Empty(PythonProcessesUnder(fixture.Runtime.Folders.Root));
    }

    [Fact]
    public async Task Clearing_the_cache_works_and_the_size_is_reported()
    {
        SkipUnlessEnabled();
        var runtime = fixture.Runtime;
        await Eventually(() => runtime.Status.CacheBytes is not null);
        RealPythonFixture.Log(string.Create(CultureInfo.InvariantCulture, $"cache before clean: {runtime.Status.CacheBytes / (1024.0 * 1024):0.0} MiB"));

        await runtime.ClearCacheAsync(TestContext.Current.CancellationToken);

        await Eventually(() => runtime.Status.CacheBytes is not null);
        RealPythonFixture.Log(string.Create(CultureInfo.InvariantCulture, $"cache after clean: {runtime.Status.CacheBytes} bytes"));
        Assert.True(runtime.Status.CacheBytes < 1024 * 1024);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "The condition did not become true in time.");
            await Task.Delay(50);
        }
    }

    private static List<int> PythonProcessesUnder(string root)
    {
        var found = new List<int>();
        foreach (var name in new[] { "python", "uv", "pythonw" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.MainModule?.FileName?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true)
                        {
                            found.Add(process.Id);
                        }
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                    {
                        // Gone, or not ours to inspect.
                    }
                }
            }
        }

        return found;
    }
}
