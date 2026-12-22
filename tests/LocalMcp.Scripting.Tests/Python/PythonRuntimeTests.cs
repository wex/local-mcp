using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Engine;
using LocalMcp.Scripting.Python;
using LocalMcp.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace LocalMcp.Scripting.Tests.Python;

/// <summary>
/// The runtime's own logic, with uv's download and processes replaced by fakes. The tests of a
/// moved folder (PLAN 7j) are in <c>PythonRuntimeMovedTests.cs</c>.
/// </summary>
public sealed partial class PythonRuntimeTests : IDisposable
{
    private const string Version = PythonPins.PythonVersion;

    private readonly AppPaths _paths = AppPaths.ForTemp();
    private readonly InMemoryPythonSettings _settings = new(new PythonSettings { Enabled = true });
    private readonly FakeDownloader _downloader = new();
    private readonly FakeRunner _runner = new();
    private readonly FakeBridgeFactory _bridges = new();
    private Uri? _proxy;
    private readonly string _machine = "0123456789abcdef";

    public void Dispose()
    {
        var root = Path.GetDirectoryName(_paths.DataDirectory)!;
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private PythonFolders Folders => PythonFolders.For(_paths);

    private bool _network = true;

    private PythonRuntime Create() =>
        new(_settings, _paths, _downloader, () => _bridges, _runner, () => _proxy, NullLogger<PythonRuntime>.Instance, _machine, () => _network);

    /// <summary>A runtime with uv and CPython already "installed".</summary>
    private PythonRuntime Ready()
    {
        InstallFiles(Folders);
        var runtime = Create();
        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        return runtime;
    }

    private static void InstallFiles(PythonFolders folders)
    {
        Directory.CreateDirectory(folders.Uv);
        File.WriteAllText(folders.UvExe, "uv");
        var python = Path.Combine(folders.CPython, $"cpython-{Version}-windows-x86_64-none");
        Directory.CreateDirectory(python);
        File.WriteAllText(Path.Combine(python, "python.exe"), "python");
    }

    private static PythonRunRequest Request(string source = "print(1)\n", double seconds = 30) => new(source, [JsonValue.Create("a")], TimeSpan.FromSeconds(seconds));

    // ---- status and install ----

    [Fact]
    public void A_fresh_machine_is_not_installed()
    {
        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.NotInstalled, runtime.Status.State);
        Assert.Equal(PythonPins.UvVersion, runtime.Status.UvVersion);
        Assert.Equal(PythonPins.PythonVersion, runtime.Status.PythonVersion);
        Assert.Null(runtime.Status.Problem);
    }

    [Fact]
    public void An_existing_install_is_ready_with_its_version()
    {
        InstallFiles(Folders);
        Directory.CreateDirectory(Path.Combine(Folders.CPython, "cpython-3.14.2-windows-x86_64-none"));
        File.WriteAllText(Path.Combine(Folders.CPython, "cpython-3.14.2-windows-x86_64-none", "python.exe"), "older");
        Directory.CreateDirectory(Path.Combine(Folders.CPython, "cpython-3.13.9-windows-x86_64-none"));

        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Equal(Version, runtime.Status.PythonVersion);
    }

    [Fact]
    public async Task Install_downloads_uv_then_installs_Python_and_reports_each_state()
    {
        using var runtime = Create();
        var states = new ConcurrentQueue<PythonRuntimeState>();
        runtime.StatusChanged += (_, _) => states.Enqueue(runtime.Status.State);
        _runner.OnRun = spec =>
        {
            Assert.Equal(PythonRuntimeState.Installing, runtime.Status.State);
            Assert.True(File.Exists(Folders.UvExe));
            var python = Path.Combine(Folders.CPython, $"cpython-{Version}-windows-x86_64-none");
            Directory.CreateDirectory(python);
            File.WriteAllText(Path.Combine(python, "python.exe"), "python");
            return Outcome(0, "Installed Python 3.14.10 in 1.0s\n");
        };

        await runtime.InstallAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Equal(Version, runtime.Status.PythonVersion);
        Assert.Equal([Folders.UvExe], _downloader.Targets);
        var spec = Assert.Single(_runner.Specs);
        Assert.Equal(Folders.UvExe, spec.Executable);
        Assert.Equal(["python", "install", "--no-config", "--no-bin", "--no-registry", PythonPins.PythonVersion], spec.Arguments);
        Assert.Equal("manual", spec.Environment["UV_PYTHON_DOWNLOADS"]);
        Assert.Equal(Folders.Temp, spec.Environment["TEMP"]);
        Assert.Equal(PythonRuntimeState.Installing, states.First());
        Assert.Contains(PythonRuntimeState.Ready, states);
        var installed = PythonInstallation.Read(Folders);
        Assert.Equal((PythonPins.UvVersion, Version), (installed.UvVersion, installed.RecordedPython));

        // Installing again is a no-op.
        await runtime.InstallAsync(TestContext.Current.CancellationToken);
        Assert.Single(_downloader.Targets);
        Assert.Single(_runner.Specs);
    }

    [Fact]
    public async Task A_failed_download_leaves_Failed_with_the_reason()
    {
        using var runtime = Create();
        _downloader.Failure = new LocalMcpException(ErrorCode.ConnectionFailed, "uv could not be downloaded from GitHub: offline");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        Assert.Equal(ex.Message, runtime.Status.Problem);
        Assert.Empty(_runner.Specs);
    }

    [Fact]
    public async Task A_failed_Python_install_leaves_Failed_with_uvs_last_line()
    {
        using var runtime = Create();
        _runner.OnRun = _ => Outcome(2, "Downloading cpython\nerror: Failed to download https://github.com/...: connection reset\n");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("connection reset", ex.Message, StringComparison.Ordinal);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        Assert.Contains("connection reset", runtime.Status.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Python_missing_after_a_successful_install_is_INTERNAL()
    {
        using var runtime = Create();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
    }

    [Fact]
    public async Task A_cancelled_install_goes_back_to_not_installed()
    {
        using var runtime = Create();
        using var cts = new CancellationTokenSource();
        _downloader.OnDownload = () => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.InstallAsync(cts.Token));

        Assert.Equal(PythonRuntimeState.NotInstalled, runtime.Status.State);
    }

    [Fact]
    public async Task Repair_removes_uv_and_Python_and_installs_again()
    {
        using var runtime = Ready();
        File.WriteAllText(Path.Combine(Folders.CPython, "stale.txt"), "x");
        _runner.OnRun = _ =>
        {
            Assert.False(File.Exists(Path.Combine(Folders.CPython, "stale.txt")));
            InstallFiles(Folders);
            return Outcome(0, string.Empty);
        };

        PythonInstallation.Write(Folders, "0.0.1", Version);

        await runtime.RepairAsync(TestContext.Current.CancellationToken);

        Assert.Equal([Folders.UvExe], _downloader.Targets);
        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Equal(PythonPins.UvVersion, PythonInstallation.Read(Folders).UvVersion);
    }

    [Fact]
    public async Task Clearing_the_cache_runs_uv_cache_clean()
    {
        using var runtime = Ready();

        await runtime.ClearCacheAsync(TestContext.Current.CancellationToken);

        var spec = Assert.Single(_runner.Specs);
        Assert.Equal(["cache", "clean", "--no-config"], spec.Arguments);
        Assert.Equal(Folders.Cache, spec.Environment["UV_CACHE_DIR"]);
    }

    [Fact]
    public async Task A_failed_cache_clean_is_INTERNAL()
    {
        using var runtime = Ready();
        _runner.OnRun = _ => Outcome(2, "error: The process cannot access the file\n");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.ClearCacheAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Contains("cannot access", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_cache_size_is_computed_in_the_background()
    {
        Directory.CreateDirectory(Path.Combine(Folders.Cache, "wheels"));
        File.WriteAllBytes(Path.Combine(Folders.Cache, "wheels", "a.whl"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(Folders.Cache, "b"), new byte[234]);
        using var runtime = Create();
        using var changed = new SemaphoreSlim(0);
        runtime.StatusChanged += (_, _) => changed.Release();

        _ = runtime.Status; // starts the computation
        await Eventually(() => runtime.Status.CacheBytes is not null);

        Assert.Equal(1234, runtime.Status.CacheBytes);
        Assert.True(changed.CurrentCount > 0);
    }

    [Fact]
    public async Task Repair_and_clearing_are_refused_while_a_run_is_active()
    {
        using var runtime = Ready();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        _runner.OnRunAsync = async (_, ct) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(ct);
            return Outcome(0, string.Empty);
        };
        var ct = TestContext.Current.CancellationToken;
        var run = runtime.RunAsync(Request(), new FakeScriptHost(), ct);
        await started.Task.WaitAsync(ct);

        var clear = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.ClearCacheAsync(ct));
        var repair = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RepairAsync(ct));

        Assert.Equal(ErrorCode.Usage, clear.Code);
        Assert.Equal(ErrorCode.Usage, repair.Code);
        release.SetResult();
        await run;
        _runner.OnRunAsync = null;
        await runtime.ClearCacheAsync(ct); // allowed again
    }

    // ---- runs ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_is_offline_only_when_windows_reports_no_network(bool network)
    {
        using var runtime = Ready();
        _runner.OnRun = _ => Outcome(0, string.Empty);

        // Read at every run, not once: a laptop goes on and off the network while the app runs.
        _network = network;
        await runtime.RunAsync(Request("print('hello')\n"), new FakeScriptHost(), TestContext.Current.CancellationToken);
        _network = !network;
        await runtime.RunAsync(Request("print('hello')\n"), new FakeScriptHost(), TestContext.Current.CancellationToken);

        var specs = _runner.Specs.ToList();
        Assert.Equal(2, specs.Count);
        Assert.Equal(!network, specs[0].Environment.ContainsKey("UV_OFFLINE"));
        Assert.Equal(network, specs[1].Environment.ContainsKey("UV_OFFLINE"));
        Assert.Equal("1", specs[network ? 1 : 0].Environment["UV_OFFLINE"]);
    }

    [Fact]
    public async Task A_run_writes_the_script_starts_the_bridge_and_runs_uv_in_the_run_folder()
    {
        using var runtime = Ready();
        _bridges.Output = new JsonObject { ["ok"] = true };
        string? script = null;
        _runner.OnRun = spec =>
        {
            script = File.ReadAllText(Path.Combine(spec.WorkingDirectory, spec.Arguments[^1]), Encoding.UTF8);
            var raw = File.ReadAllBytes(Path.Combine(spec.WorkingDirectory, spec.Arguments[^1]));
            Assert.False(raw.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }), "main.py must not start with a byte-order mark");
            return Outcome(0, "hello\n");
        };

        var result = await runtime.RunAsync(Request("﻿# /// script\r\n# dependencies = ['pyserial']\r\n# ///\r\nprint('hello')\r\n"), new FakeScriptHost(), TestContext.Current.CancellationToken);

        Assert.Equal("""{"ok":true}""", result.Output!.ToJsonString());
        Assert.Equal("hello\n", result.Console);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Version, result.PythonVersion);
        Assert.False(result.PackagesInstalled);
        Assert.Equal("# /// script\n# dependencies = ['pyserial']\n# ///\nprint('hello')\n", script);

        var spec = Assert.Single(_runner.Specs);
        var bridge = Assert.Single(_bridges.Started);
        Assert.Equal(Folders.UvExe, spec.Executable);
        Assert.Matches("^main-[0-9a-f]{32}\\.py$", spec.Arguments[^1]);
        Assert.Equal(["run", "--no-project", "--no-config", "--no-sources", "--managed-python", "--python", PythonPins.PythonVersion, "--script"], spec.Arguments.Take(8));
        Assert.Equal(bridge.RunFolder, spec.WorkingDirectory);
        Assert.StartsWith(Folders.Runs, spec.WorkingDirectory, StringComparison.Ordinal);
        Assert.Equal(spec.WorkingDirectory, spec.Environment["TEMP"]);
        Assert.Equal(bridge.PipeName, spec.Environment["LOCALMCP_PIPE"]);
        Assert.Equal(bridge.Token, spec.Environment["LOCALMCP_TOKEN"]);
        Assert.Equal(bridge.ModuleDirectory, spec.Environment["PYTHONPATH"]);
        Assert.Equal("never", spec.Environment["UV_PYTHON_DOWNLOADS"]);
        Assert.Equal((ulong)PythonSettings.DefaultMemoryLimitBytes, spec.MemoryLimitBytes);
        Assert.Equal(PythonRuntime.RunProcessLimit, spec.ActiveProcessLimit);
        Assert.Equal(TimeSpan.FromSeconds(30), spec.TimeCap.Cap);
        Assert.Equal(TimeSpan.FromSeconds(30) + RunTimeCap.CeilingMargin, spec.TimeCap.Ceiling);
        Assert.Equal(ScriptLimits.Default.MaxConsoleBytes, spec.MaxConsoleBytes);
        Assert.Equal("[\"a\"]", new JsonArray([.. bridge.Args.Select(a => a?.DeepClone())]).ToJsonString());

        Assert.True(bridge.Disposed);
        Assert.False(Directory.Exists(spec.WorkingDirectory));
    }

    [Fact]
    public async Task The_time_cap_is_the_lower_of_the_request_and_the_settings()
    {
        await _settings.SaveAsync(new PythonSettings { Enabled = true, Timeout = TimeSpan.FromSeconds(10) }, TestContext.Current.CancellationToken);
        using var runtime = Ready();

        await runtime.RunAsync(Request(seconds: 600), new FakeScriptHost(), TestContext.Current.CancellationToken);

        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(_runner.Specs).TimeCap.Cap);
    }

    [Fact]
    public async Task The_system_proxy_is_passed_on()
    {
        _proxy = new Uri("http://proxy.corp.example:3128/");
        using var runtime = Ready();

        await runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken);

        var env = Assert.Single(_runner.Specs).Environment;
        Assert.Equal("http://proxy.corp.example:3128/", env["HTTPS_PROXY"]);
        Assert.Equal("http://proxy.corp.example:3128/", env["HTTP_PROXY"]);
    }

    [Fact]
    public async Task Turned_off_is_USAGE()
    {
        await _settings.SaveAsync(new PythonSettings { Enabled = false }, TestContext.Current.CancellationToken);
        using var runtime = Ready();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("turn it on", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Specs);
    }

    [Fact]
    public async Task Not_installed_is_USAGE()
    {
        using var runtime = Create();

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("install it in the app", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bad_block_or_a_package_off_the_allow_list_is_USAGE_before_anything_runs()
    {
        await _settings.SaveAsync(new PythonSettings { Enabled = true, AllowedPackages = ["pyserial"] }, TestContext.Current.CancellationToken);
        using var runtime = Ready();
        var ct = TestContext.Current.CancellationToken;

        var tool = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request("# /// script\n# [tool.uv]\n# ///\n"), new FakeScriptHost(), ct));
        var notAllowed = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request("# /// script\n# dependencies = ['requests']\n# ///\n"), new FakeScriptHost(), ct));

        Assert.Equal(ErrorCode.Usage, tool.Code);
        Assert.Equal(ErrorCode.Usage, notAllowed.Code);
        Assert.Contains("requests", notAllowed.Message, StringComparison.Ordinal);
        Assert.Equal(["pyserial"], runtime.Inspect("# /// script\n# dependencies = ['PySerial>=3']\n# ///\n").PackageNames);
        Assert.Empty(_runner.Specs);
        Assert.Empty(_bridges.Started);
    }

    [Fact]
    public async Task A_non_zero_exit_is_SCRIPT_ERROR_with_the_end_of_the_console()
    {
        using var runtime = Ready();
        _bridges.Output = new JsonObject { ["ignored"] = true };
        _runner.OnRun = _ => Outcome(1, "before\nTraceback (most recent call last):\n  File \"main.py\", line 2\nValueError: boom\n");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ScriptError, ex.Code);
        Assert.Contains("exit code 1", ex.Message, StringComparison.Ordinal);
        Assert.EndsWith("ValueError: boom", ex.Message, StringComparison.Ordinal);
        Assert.Equal(("before\nTraceback (most recent call last):\n  File \"main.py\", line 2\nValueError: boom\n", false), ScriptFailure.ReadConsole(ex));
        Assert.Equal(1, (int)ex.Details!["exit_code"]!);
    }

    [Fact]
    public async Task The_time_cap_is_TIMEOUT_and_the_memory_cap_LIMIT_EXCEEDED()
    {
        using var runtime = Ready();
        var ct = TestContext.Current.CancellationToken;

        _runner.OnRun = _ => Outcome(unchecked((int)0xC0DE0001), "working\n") with { TimeCheck = new RunTimeCheck(TimeSpan.Zero, TimeSpan.FromSeconds(2.5), TimeSpan.Zero, TimeSpan.FromSeconds(2.5), false) };
        var timeout = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(seconds: 2.5), new FakeScriptHost(), ct));
        _runner.OnRun = _ => Outcome(1, "MemoryError\n") with { MemoryLimitHit = true };
        var memory = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), ct));

        Assert.Equal(ErrorCode.Timeout, timeout.Code);
        Assert.Contains("timeout of 2.5 s", timeout.Message, StringComparison.Ordinal);
        Assert.Equal("working\n", ScriptFailure.ReadConsole(timeout)!.Value.Console);
        Assert.Equal(ErrorCode.LimitExceeded, memory.Code);
        Assert.Contains("1024 MiB", memory.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_oversize_output_is_LIMIT_EXCEEDED()
    {
        using var runtime = Ready();
        _bridges.Output = JsonValue.Create(new string('x', ScriptLimits.Default.MaxOutputBytes + 1));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.LimitExceeded, ex.Code);
    }

    [Fact]
    public async Task Downloaded_packages_are_reported_and_the_runs_environment_is_deleted()
    {
        using var runtime = Ready();
        var other = Path.Combine(Folders.Cache, "environments-v2", "keep-me-0123");
        Directory.CreateDirectory(other);
        _runner.OnRun = spec =>
        {
            var stem = Path.GetFileNameWithoutExtension(spec.Arguments[^1]);
            Directory.CreateDirectory(Path.Combine(Folders.Cache, "environments-v2", stem + "-48382760813104fb", "Lib"));
            Directory.CreateDirectory(Path.Combine(Folders.Cache, "archive-v0", Guid.NewGuid().ToString("N")));
            return Outcome(0, "Installed 1 package in 5ms\n");
        };

        var first = await runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken);
        _runner.OnRun = _ => Outcome(0, "Installed 1 package in 5ms\n");
        var second = await runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken);

        Assert.True(first.PackagesInstalled);
        Assert.False(second.PackagesInstalled);
        Assert.Equal([other], Directory.GetDirectories(Path.Combine(Folders.Cache, "environments-v2")));
    }

    [Fact]
    public async Task Cancelling_a_run_throws_and_cleans_up()
    {
        using var runtime = Ready();
        using var cts = new CancellationTokenSource();
        _runner.OnRunAsync = async (_, ct) =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return Outcome(0, string.Empty);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), cts.Token));

        Assert.Empty(Directory.GetDirectories(Folders.Runs));
        Assert.True(Assert.Single(_bridges.Started).Disposed);
    }

    [Fact]
    public async Task Turning_Python_off_stops_running_scripts()
    {
        using var runtime = Ready();
        var started = new TaskCompletionSource();
        _runner.OnRunAsync = async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Outcome(0, string.Empty);
        };
        var ct = TestContext.Current.CancellationToken;
        var run = runtime.RunAsync(Request(), new FakeScriptHost(), ct);
        await started.Task.WaitAsync(ct);

        await _settings.SaveAsync(_settings.Current with { Enabled = false }, ct);

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => run);
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("turned off", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bridge_that_fails_to_start_leaves_nothing_behind()
    {
        using var runtime = Ready();
        _bridges.OnStart = _ => throw new LocalMcpException(ErrorCode.Internal, "no pipe");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal("no pipe", ex.Message);
        Assert.Empty(Directory.GetDirectories(Folders.Runs));
        Assert.Empty(_runner.Specs);
        _bridges.OnStart = null;
        await runtime.ClearCacheAsync(TestContext.Current.CancellationToken); // the run is no longer counted
    }

    [Fact]
    public void Leftover_run_folders_and_environments_are_removed_at_start()
    {
        var leftover = Path.Combine(Folders.Runs, "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "main-0123456789abcdef0123456789abcdef.py"), "x");
        var environment = Path.Combine(Folders.Cache, "environments-v2", "main-0123456789abcdef0123456789abcdef-48382760813104fb");
        Directory.CreateDirectory(environment);

        using var runtime = Create();

        Assert.False(Directory.Exists(leftover));
        Assert.False(Directory.Exists(environment));
    }

    [Fact]
    public void The_modules_register_the_settings_and_the_runtime()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_paths);
        services.AddSingleton<IPythonHostBridgeFactory>(_bridges);
        services.AddServiceModules(typeof(PythonPins).Assembly, typeof(ScriptingAssembly).Assembly);
        using var provider = services.BuildServiceProvider();

        Assert.False(provider.GetRequiredService<IPythonSettings>().Current.Enabled);
        Assert.Equal(PythonRuntimeState.NotInstalled, provider.GetRequiredService<IPythonRuntime>().Status.State);
    }

    // ---- pins and updates ----

    [Fact]
    public async Task Another_uv_than_the_pin_is_UpdateNeeded_and_runs_are_refused()
    {
        InstallOld("0.0.1", Version);
        using var runtime = Create();

        var status = runtime.Status;
        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.RunAsync(Request(), new FakeScriptHost(), TestContext.Current.CancellationToken));

        Assert.Equal(PythonRuntimeState.UpdateNeeded, status.State);
        Assert.Equal(Version, status.PythonVersion);
        Assert.Contains("uv 0.0.1", status.Problem, StringComparison.Ordinal);
        Assert.Contains($"uv {PythonPins.UvVersion}", status.Problem, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Equal(PythonRuntime.UpdateNeededMessage, ex.Message);
        Assert.Contains("install it in the app", ex.Message, StringComparison.Ordinal);
        Assert.Empty(_runner.Specs);
        Assert.Empty(_bridges.Started);
    }

    [Fact]
    public void Another_Python_than_the_pin_is_UpdateNeeded()
    {
        InstallOld(PythonPins.UvVersion, "3.14.2");
        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.UpdateNeeded, runtime.Status.State);
        Assert.Equal("3.14.2", runtime.Status.PythonVersion);
        Assert.Contains("Python 3.14.2", runtime.Status.Problem, StringComparison.Ordinal);
        Assert.Contains($"Python {PythonPins.PythonVersion}", runtime.Status.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void An_install_without_a_record_was_made_with_the_first_uv_pin()
    {
        InstallOld(null, Version);
        using var runtime = Create();

        var expected = PythonInstallation.UnrecordedUvVersion == PythonPins.UvVersion ? PythonRuntimeState.Ready : PythonRuntimeState.UpdateNeeded;
        Assert.Equal(expected, runtime.Status.State);
    }

    [Fact]
    public void A_damaged_record_is_UpdateNeeded()
    {
        InstallOld(PythonPins.UvVersion, Version);
        File.WriteAllText(Folders.InstallRecord, "{ not json");
        using var runtime = Create();

        Assert.Equal(PythonRuntimeState.UpdateNeeded, runtime.Status.State);
    }

    [Fact]
    public void Uvs_minor_version_link_and_unfinished_folders_are_not_installs()
    {
        InstallOld(PythonPins.UvVersion, "3.14.2");
        Directory.CreateDirectory(Path.Combine(Folders.CPython, "cpython-3.14-windows-x86_64-none"));
        File.WriteAllText(Path.Combine(Folders.CPython, "cpython-3.14-windows-x86_64-none", "python.exe"), "x");
        Directory.CreateDirectory(PythonFolder(Version)); // no python.exe

        var installed = PythonInstallation.Read(Folders);

        Assert.Equal(["3.14.2"], installed.PythonVersions);
    }

    [Fact]
    public async Task Installing_an_update_replaces_uv_installs_the_new_Python_and_removes_the_old_one()
    {
        InstallOld("0.0.1", "3.14.2");
        var cached = Path.Combine(Folders.Cache, "archive-v0", "abc", "six.py");
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        File.WriteAllText(cached, "cached");
        using var runtime = Create();
        _runner.OnRun = spec =>
        {
            if (spec.Arguments[1] == "install")
            {
                Assert.Equal(PythonRuntimeState.Installing, runtime.Status.State);
                Assert.Equal(Folders.StagedUvExe, spec.Executable);
                Assert.True(File.Exists(Folders.StagedUvExe));
                Assert.Equal("old-uv", File.ReadAllText(Folders.UvExe));
            }

            return FakeUv(spec);
        };

        await runtime.InstallAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Equal(Version, runtime.Status.PythonVersion);
        Assert.Null(runtime.Status.Problem);
        Assert.Equal([Folders.StagedUvExe], _downloader.Targets);
        Assert.Equal("uv", File.ReadAllText(Folders.UvExe));
        Assert.False(Directory.Exists(Folders.UvStaging));
        Assert.True(File.Exists(Path.Combine(PythonFolder(Version), "python.exe")));
        Assert.False(Directory.Exists(PythonFolder("3.14.2")));
        Assert.True(File.Exists(cached));

        var specs = _runner.Specs;
        Assert.Equal(2, specs.Length);
        Assert.Equal(PythonRuntime.InstallArguments, specs[0].Arguments);
        Assert.Equal(Folders.UvExe, specs[1].Executable);
        Assert.Equal(["python", "uninstall", "--no-config", "3.14.2"], specs[1].Arguments);
        Assert.Equal(Folders.CPython, specs[1].Environment["UV_PYTHON_INSTALL_DIR"]);
        Assert.Equal("never", specs[1].Environment["UV_PYTHON_DOWNLOADS"]);

        var installed = PythonInstallation.Read(Folders);
        Assert.Equal((PythonPins.UvVersion, Version), (installed.UvVersion, installed.RecordedPython));
        using var restarted = Create();
        Assert.Equal(PythonRuntimeState.Ready, restarted.Status.State);
    }

    [Fact]
    public async Task A_new_Python_with_the_same_uv_keeps_uv_and_deletes_an_old_Python_uv_did_not_remove()
    {
        InstallOld(PythonPins.UvVersion, "3.14.2");
        using var runtime = Create();
        _runner.OnRun = spec => spec.Arguments[1] == "uninstall" ? Outcome(2, "error: something went wrong\n") : FakeUv(spec);

        await runtime.InstallAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PythonRuntimeState.Ready, runtime.Status.State);
        Assert.Empty(_downloader.Targets);
        Assert.Equal(Folders.UvExe, _runner.Specs[0].Executable);
        Assert.Equal("old-uv", File.ReadAllText(Folders.UvExe));
        Assert.False(Directory.Exists(PythonFolder("3.14.2")));
        Assert.True(Directory.Exists(PythonFolder(Version)));
    }

    [Fact]
    public async Task A_failed_download_of_the_update_keeps_the_old_install_and_says_so()
    {
        InstallOld("0.0.1", "3.14.2");
        using var runtime = Create();
        _downloader.Failure = new LocalMcpException(ErrorCode.ConnectionFailed, "uv could not be downloaded from GitHub: offline");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("offline", ex.Message, StringComparison.Ordinal);
        Assert.Contains("uv 0.0.1 and Python 3.14.2 are still installed and intact", ex.Message, StringComparison.Ordinal);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        Assert.Equal(ex.Message, runtime.Status.Problem);
        Assert.Empty(_runner.Specs);
        AssertOldInstallIntact();

        using var restarted = Create();
        Assert.Equal(PythonRuntimeState.UpdateNeeded, restarted.Status.State);
    }

    [Fact]
    public async Task A_failed_Python_install_during_an_update_keeps_the_old_install()
    {
        InstallOld("0.0.1", "3.14.2");
        using var runtime = Create();
        _runner.OnRun = _ => Outcome(2, "Downloading cpython\nerror: connection reset\n");

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Equal(ErrorCode.ConnectionFailed, ex.Code);
        Assert.Contains("connection reset", ex.Message, StringComparison.Ordinal);
        Assert.Contains("still installed and intact", ex.Message, StringComparison.Ordinal);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
        AssertOldInstallIntact();
        Assert.Equal("0.0.1", PythonInstallation.Read(Folders).UvVersion);
    }

    [Fact]
    public async Task A_failed_update_that_left_the_old_install_incomplete_says_Repair()
    {
        InstallOld("0.0.1", "3.14.2");
        using var runtime = Create();
        _runner.OnRun = _ =>
        {
            Directory.Delete(PythonFolder("3.14.2"), recursive: true);
            return Outcome(2, "error: disk full\n");
        };

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => runtime.InstallAsync(TestContext.Current.CancellationToken));

        Assert.Contains("disk full", ex.Message, StringComparison.Ordinal);
        Assert.Contains("no longer complete", ex.Message, StringComparison.Ordinal);
        Assert.Equal(PythonRuntimeState.Failed, runtime.Status.State);
    }

    [Fact]
    public async Task A_cancelled_update_goes_back_to_UpdateNeeded()
    {
        InstallOld("0.0.1", "3.14.2");
        using var runtime = Create();
        using var cts = new CancellationTokenSource();
        _downloader.OnDownload = () => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.InstallAsync(cts.Token));

        Assert.Equal(PythonRuntimeState.UpdateNeeded, runtime.Status.State);
        AssertOldInstallIntact();
    }

    // ---- the time cap and approval waits (fake time) ----

    [Fact]
    public async Task A_run_that_waits_for_approval_longer_than_its_cap_finishes()
    {
        var time = new FakeTimeProvider();
        var host = new ApprovalHost(time) { During = Window(3, 93) };
        using var runtime = Ready();

        var run = await StartTimed(runtime, time, host, runsFor: TimeSpan.FromSeconds(98), capSeconds: 10);
        await RunTimeCapTests.Drive(time, run, TimeSpan.FromSeconds(1));

        var result = await run;
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.ElapsedMs >= 98_000, result.ElapsedMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_run_whose_own_work_exceeds_the_cap_times_out_with_the_split()
    {
        var time = new FakeTimeProvider();
        var host = new ApprovalHost(time) { During = Window(2, 22) };
        using var runtime = Ready();

        var run = await StartTimed(runtime, time, host, runsFor: TimeSpan.FromHours(1), capSeconds: 10);
        await RunTimeCapTests.Drive(time, run, TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => run);
        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.Equal(
            "The script ran longer than its timeout of 10 s and was stopped (10 s of script time and 20 s waiting for the user's approval, which does not count).",
            ex.Message);
        Assert.Equal("console\n", ScriptFailure.ReadConsole(ex)!.Value.Console);
    }

    [Fact]
    public async Task The_ceiling_ends_a_run_that_keeps_waiting_for_approval()
    {
        var time = new FakeTimeProvider();
        var host = new ApprovalHost(time) { During = Window(1, double.PositiveInfinity) };
        using var runtime = Ready();

        var run = await StartTimed(runtime, time, host, runsFor: TimeSpan.FromHours(2), capSeconds: 10);
        await RunTimeCapTests.Drive(time, run, TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => run);
        Assert.Equal(ErrorCode.Timeout, ex.Code);
        Assert.Equal(
            "The script was stopped after 610 s in all: a run may take at most its timeout of 10 s plus 10 minutes, however long it waits for approvals (1 s of script time and 609 s waiting for the user's approval, which does not count).",
            ex.Message);
    }

    [Fact]
    public async Task Waits_before_the_run_do_not_count_for_it()
    {
        var time = new FakeTimeProvider();
        var host = new ApprovalHost(time) { Before = TimeSpan.FromSeconds(50) };
        using var runtime = Ready();

        var run = await StartTimed(runtime, time, host, runsFor: TimeSpan.FromHours(1), capSeconds: 10);
        await RunTimeCapTests.Drive(time, run, TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<LocalMcpException>(() => run);
        Assert.Contains("(10 s of script time and 0 s waiting", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Starts a run whose "process" ends after <paramref name="runsFor"/> of fake time, its time cap
    /// checked as the real runner does; returns once the process has started.
    /// </summary>
    private async Task<Task<PythonRunResult>> StartTimed(PythonRuntime runtime, FakeTimeProvider time, ApprovalHost host, TimeSpan runsFor, double capSeconds)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.OnRunAsync = async (spec, ct) =>
        {
            var start = time.GetTimestamp();
            host.Start = start;
            var exited = Task.Delay(runsFor, time, ct);

            // WaitAsync sets its first timer before it returns, so the test's first Advance cannot come before it.
            var waiting = spec.TimeCap.WaitAsync(exited, time, start, ct);
            started.SetResult();
            var check = await waiting;
            return new JobProcessOutcome(check is null ? 0 : 1, "console\n", false, "console\n", check, false, time.GetElapsedTime(start));
        };

        var run = runtime.RunAsync(Request(seconds: capSeconds), host, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        return run;
    }

    /// <summary>An approval wait from <paramref name="from"/> to <paramref name="to"/> seconds into the run.</summary>
    private static Func<TimeSpan, TimeSpan> Window(double from, double to) => elapsed =>
    {
        var start = TimeSpan.FromSeconds(from);
        var end = double.IsPositiveInfinity(to) ? TimeSpan.MaxValue : TimeSpan.FromSeconds(to);
        return elapsed <= start ? TimeSpan.Zero : (elapsed < end ? elapsed : end) - start;
    };

    private string PythonFolder(string version) => Path.Combine(Folders.CPython, $"cpython-{version}-windows-x86_64-none");

    /// <summary>uv and CPython of other versions; <paramref name="uvVersion"/> null writes no record (an install from before Wave 11).</summary>
    private void InstallOld(string? uvVersion, string pythonVersion)
    {
        Directory.CreateDirectory(Folders.Uv);
        File.WriteAllText(Folders.UvExe, "old-uv");
        Directory.CreateDirectory(PythonFolder(pythonVersion));
        File.WriteAllText(Path.Combine(PythonFolder(pythonVersion), "python.exe"), "python");
        if (uvVersion is not null)
        {
            PythonInstallation.Write(Folders, uvVersion, pythonVersion);
        }
    }

    private void AssertOldInstallIntact()
    {
        Assert.Equal("old-uv", File.ReadAllText(Folders.UvExe));
        Assert.True(File.Exists(Path.Combine(PythonFolder("3.14.2"), "python.exe")));
        Assert.False(Directory.Exists(Folders.UvStaging));
    }

    /// <summary>What uv does for <c>python install</c> (the pinned version appears) and <c>python uninstall</c> (the version goes).</summary>
    private JobProcessOutcome FakeUv(JobProcessSpec spec)
    {
        switch (spec.Arguments[1])
        {
            case "install":
                Directory.CreateDirectory(PythonFolder(Version));
                File.WriteAllText(Path.Combine(PythonFolder(Version), "python.exe"), "python");
                break;
            case "uninstall":
                Directory.Delete(PythonFolder(spec.Arguments[^1]), recursive: true);
                break;
        }

        return Outcome(0, string.Empty);
    }

    private sealed class ApprovalHost(FakeTimeProvider time) : IScriptHost
    {
        /// <summary>Waits of earlier calls in the session, before this run.</summary>
        public TimeSpan Before { get; init; }

        /// <summary>This run's waits so far, by the time since its start.</summary>
        public Func<TimeSpan, TimeSpan> During { get; init; } = _ => TimeSpan.Zero;

        public long? Start { get; set; }

        public TimeSpan ApprovalWait => Before + (Start is { } start ? During(time.GetElapsedTime(start)) : TimeSpan.Zero);

        public Task<string> OpenAsync(string profile, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<QueryResult> QueryAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ExecResult> ExecAsync(string profile, string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<TableInfo>> TablesAsync(string profile, string? schema, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<QueryResult> WorkspaceQueryAsync(string sql, IReadOnlyList<object?> parameters, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static JobProcessOutcome Outcome(int exitCode, string console) =>
        new(exitCode, console, false, console, null, false, TimeSpan.FromMilliseconds(12));

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "The condition did not become true in time.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeDownloader : IUvDownloader
    {
        private readonly ConcurrentQueue<string> _targets = new();

        public IReadOnlyList<string> Targets => _targets.ToArray();

        public LocalMcpException? Failure { get; set; }

        public Action? OnDownload { get; set; }

        /// <summary>Why <c>uv.exe</c> fails the signature check, or null when it passes.</summary>
        public string? SignerProblem { get; set; }

        public ConcurrentQueue<string> SignerChecks { get; } = new();

        public string? CheckSigner(string uvExePath)
        {
            SignerChecks.Enqueue(uvExePath);
            return SignerProblem;
        }

        public Task DownloadAsync(string uvExePath, CancellationToken cancellationToken)
        {
            _targets.Enqueue(uvExePath);
            OnDownload?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null)
            {
                throw Failure;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(uvExePath)!);
            File.WriteAllText(uvExePath, "uv");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRunner : IJobProcessRunner
    {
        private readonly ConcurrentQueue<JobProcessSpec> _specs = new();

        public JobProcessSpec[] Specs => _specs.ToArray();

        public Func<JobProcessSpec, JobProcessOutcome> OnRun { get; set; } = _ => Outcome(0, string.Empty);

        public Func<JobProcessSpec, CancellationToken, Task<JobProcessOutcome>>? OnRunAsync { get; set; }

        public Task<JobProcessOutcome> RunAsync(JobProcessSpec spec, CancellationToken cancellationToken)
        {
            _specs.Enqueue(spec);
            return OnRunAsync is { } run ? run(spec, cancellationToken) : Task.FromResult(OnRun(spec));
        }
    }
}
