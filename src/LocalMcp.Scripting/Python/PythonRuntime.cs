using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Scripting.Engine;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Scripting.Python;

/// <summary>
/// The app-managed Python (PLAN 7h, WP 10A): uv downloaded and checked by
/// <see cref="IUvDownloader"/>, CPython <see cref="PythonPins.PythonVersion"/> installed by uv,
/// both under <see cref="PythonFolders"/>; scripts run with <c>uv run --script</c> in a job object
/// (<see cref="IJobProcessRunner"/>) with the environment of <see cref="PythonEnvironment"/>.
/// </summary>
/// <remarks>
/// <para><b>State.</b> Read from disk when the runtime is created: Ready when <c>uv.exe</c> and a
/// managed CPython of the pinned version are there. One install, repair or cache clean at a time;
/// repair and cache clean are refused while a run is active, and runs are refused while they
/// work. The cache size is computed in the background the first time the status is read after it
/// may have changed; <see cref="StatusChanged"/> reports it.</para>
/// <para><b>Runs.</b> Each run gets a fresh folder under <c>runs\</c> holding the script as
/// <c>main-&lt;run id&gt;.py</c> (<see cref="ScriptName"/>)
/// (UTF-8 without a byte-order mark, line ends <c>\n</c>: the text <see cref="Pep723"/> read, so
/// uv sees the same block) and serving as TEMP; it is deleted afterwards, and leftovers of an
/// earlier app are deleted when the runtime starts. The time cap is wall-clock time from the
/// start of uv, so the first run of a new package set spends some of it installing; host calls
/// (and any approval they wait for) count too.</para>
/// <para><b>Packages installed.</b> uv makes each run's environment afresh and prints
/// "Installed N packages" even when it only links cached packages, so that line says nothing
/// about downloads. The result's flag compares uv's unpacked-package cache before and after the
/// run instead (<see cref="CountArchives"/>). The run's environment is deleted afterwards
/// (<see cref="DeleteScriptEnvironments"/>).</para>
/// <para><b>Turning Python off</b> stops every active run at once
/// (<see cref="ErrorCode.Usage"/>); disposing the runtime (app exit) does too, and the job
/// objects kill their processes when closed in any case.</para>
/// </remarks>
internal sealed partial class PythonRuntime : IPythonRuntime, IDisposable
{
    /// <summary>uv's arguments for a run of <paramref name="script"/>, a file in the working directory.</summary>
    public static IReadOnlyList<string> RunArguments(string script) =>
        ["run", "--no-project", "--no-config", "--no-sources", "--managed-python", "--python", PythonPins.PythonVersion, "--script", script];

    /// <summary>
    /// The script's file name in its run folder. uv keeps a script's environment in its cache
    /// under <c>environments-v2\&lt;file stem&gt;-&lt;hash of its path&gt;</c>; a name of its own
    /// per run lets the runtime delete that environment afterwards, so the cache does not grow
    /// with every run (the packages themselves stay cached).
    /// </summary>
    public static string ScriptName(string runId) => $"main-{runId}.py";

    /// <summary>uv's arguments for installing CPython: nothing into <c>~\.local\bin</c> or the registry.</summary>
    public static readonly IReadOnlyList<string> InstallArguments =
        ["python", "install", "--no-config", "--no-bin", "--no-registry", PythonPins.PythonVersion];

    public static readonly IReadOnlyList<string> CacheCleanArguments = ["cache", "clean", "--no-config"];

    /// <summary>Processes a run may have at once (uv, its launcher, Python, helpers).</summary>
    public const uint RunProcessLimit = 32;

    private const int MessageConsoleBytes = 2048;
    private const ulong MaintenanceMemoryBytes = 4UL * 1024 * 1024 * 1024;
    private static readonly TimeSpan MaintenanceTimeout = TimeSpan.FromMinutes(15);

    private readonly IPythonSettings _settings;
    private readonly IUvDownloader _downloader;
    private readonly Func<IPythonHostBridgeFactory> _bridges;
    private readonly IJobProcessRunner _runner;
    private readonly Func<Uri?> _proxy;
    private readonly ILogger<PythonRuntime> _logger;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly Lock _lock = new();
    private CancellationTokenSource _runsStopped = new();
    private PythonRuntimeState _state;
    private string? _problem;
    private string _pythonVersion = PythonPins.PythonVersion;
    private long? _cacheBytes;
    private bool _cacheKnown;
    private bool _cacheComputing;
    private int _activeRuns;
    private bool _maintenance;
    private bool _disposed;

    public PythonRuntime(
        IPythonSettings settings,
        AppPaths paths,
        IUvDownloader downloader,
        Func<IPythonHostBridgeFactory> bridges,
        IJobProcessRunner runner,
        Func<Uri?> proxy,
        ILogger<PythonRuntime> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(paths);
        _settings = settings;
        _downloader = downloader;
        _bridges = bridges;
        _runner = runner;
        _proxy = proxy;
        _logger = logger;
        Folders = PythonFolders.For(paths);

        DeleteLeftoverRuns();
        (_state, _pythonVersion) = Detect() is { } version ? (PythonRuntimeState.Ready, version) : (PythonRuntimeState.NotInstalled, PythonPins.PythonVersion);
        _settings.Changed += OnSettingsChanged;
    }

    public event EventHandler? StatusChanged;

    public PythonFolders Folders { get; }

    public PythonRuntimeStatus Status
    {
        get
        {
            bool compute;
            PythonRuntimeStatus status;
            lock (_lock)
            {
                compute = !_cacheKnown && !_cacheComputing && !_disposed;
                _cacheComputing |= compute;
                status = new PythonRuntimeStatus(_state, PythonPins.UvVersion, _pythonVersion, _cacheBytes, _problem);
            }

            if (compute)
            {
                _ = Task.Run(ComputeCacheSize);
            }

            return status;
        }
    }

    public async Task InstallAsync(CancellationToken cancellationToken)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Detect() is { } version && File.Exists(Folders.UvExe))
            {
                SetState(PythonRuntimeState.Ready, null, version);
                return;
            }

            await InstallCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public async Task RepairAsync(CancellationToken cancellationToken)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BeginMaintenance();
            try
            {
                SetState(PythonRuntimeState.Installing, null);
                try
                {
                    DeleteDirectory(Folders.Uv);
                    DeleteDirectory(Folders.CPython);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var error = CoreText.Error(ErrorCode.Internal, ex, "Python.Install.NotRemoved", ex.Message);
                    SetState(PythonRuntimeState.Failed, error.Message);
                    throw error;
                }

                await InstallCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndMaintenance();
            }
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public async Task ClearCacheAsync(CancellationToken cancellationToken)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            BeginMaintenance();
            try
            {
                if (File.Exists(Folders.UvExe))
                {
                    var outcome = await RunMaintenanceAsync(CacheCleanArguments, allowPythonDownloads: false, cancellationToken).ConfigureAwait(false);
                    if (outcome.ExitCode != 0 || outcome.TimedOut || outcome.MemoryLimitHit)
                    {
                        LogUvFailed("cache clean", outcome.ExitCode, outcome.ConsoleEnd);
                        throw CoreText.Error(ErrorCode.Internal, "Python.Cache.NotCleared", LastLine(outcome.ConsoleEnd));
                    }
                }
                else
                {
                    DeleteDirectory(Folders.Cache);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                throw CoreText.Error(ErrorCode.Internal, ex, "Python.Cache.NotCleared", ex.Message);
            }
            finally
            {
                EndMaintenance();
                InvalidateCacheSize();
            }
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public PythonScriptInfo Inspect(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var info = Pep723.Parse(source);
        Pep723.CheckAllowed(info, _settings.Current.AllowedPackages);
        return info;
    }

    public async Task<PythonRunResult> RunAsync(PythonRunRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);
        cancellationToken.ThrowIfCancellationRequested();

        var settings = _settings.Current;
        if (!settings.Enabled)
        {
            throw new LocalMcpException(ErrorCode.Usage, "Python is turned off in local-mcp. The user can turn it on in the app (Scripts page, Python section).");
        }

        switch (Status.State)
        {
            case PythonRuntimeState.Ready:
                break;
            case PythonRuntimeState.Installing:
                throw new LocalMcpException(ErrorCode.Usage, "Python is being installed in local-mcp. Try again when the app shows it ready.");
            default:
                throw new LocalMcpException(ErrorCode.Usage, "Python is not installed in local-mcp. The user can install it in the app (Scripts page, Python section).");
        }

        if (request.Timeout <= TimeSpan.Zero)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The timeout must be positive.");
        }

        var source = Pep723.NormalizeSource(request.Source);
        Inspect(source);
        var timeout = request.Timeout < settings.Timeout ? request.Timeout : settings.Timeout;
        var limits = ScriptLimits.Default;

        CancellationToken stopped;
        lock (_lock)
        {
            if (_maintenance || _state != PythonRuntimeState.Ready)
            {
                throw new LocalMcpException(ErrorCode.Usage, "local-mcp is repairing Python or clearing its package cache. Try again in a moment.");
            }

            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeRuns++;
            stopped = _runsStopped.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopped);
        var runId = Guid.NewGuid().ToString("N");
        var runFolder = Path.Combine(Folders.Runs, runId);
        var script = ScriptName(runId);
        var packagesInstalled = false;
        try
        {
            Directory.CreateDirectory(runFolder);
            var archivesBefore = CountArchives();
            await File.WriteAllTextAsync(Path.Combine(runFolder, script), source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), linked.Token).ConfigureAwait(false);

            var bridge = await _bridges().StartAsync(host, runFolder, request.Args, linked.Token).ConfigureAwait(false);
            JobProcessOutcome outcome;
            JsonNode? output;
            await using (bridge.ConfigureAwait(false))
            {
                var spec = new JobProcessSpec(
                    Folders.UvExe,
                    RunArguments(script),
                    runFolder,
                    PythonEnvironment.Build(Folders, runFolder, _proxy(), allowPythonDownloads: false, bridge),
                    (ulong)settings.MemoryLimitBytes,
                    RunProcessLimit,
                    timeout,
                    limits.MaxConsoleBytes);
                outcome = await _runner.RunAsync(spec, linked.Token).ConfigureAwait(false);
                output = outcome.ExitCode == 0 && !outcome.TimedOut && !outcome.MemoryLimitHit ? bridge.Output : null;
            }

            packagesInstalled = CountArchives() > archivesBefore;
            return Result(outcome, output, settings, timeout, limits, packagesInstalled);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new LocalMcpException(ErrorCode.Usage, "Python was turned off in local-mcp while the script ran; it was stopped.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            LogRunFailed(ex);
            throw new LocalMcpException(ErrorCode.Internal, "local-mcp could not start the Python script. The details are in the app's log.", ex);
        }
        finally
        {
            lock (_lock)
            {
                _activeRuns--;
            }

            TryDeleteDirectory(runFolder);
            DeleteScriptEnvironments(Path.GetFileNameWithoutExtension(script));
            if (packagesInstalled)
            {
                InvalidateCacheSize();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _settings.Changed -= OnSettingsChanged;
        _runsStopped.Cancel();
        _maintenanceGate.Dispose();
    }

    private PythonRunResult Result(JobProcessOutcome outcome, JsonNode? output, PythonSettings settings, TimeSpan timeout, ScriptLimits limits, bool packagesInstalled)
    {
        if (outcome.MemoryLimitHit)
        {
            throw Failure(
                ErrorCode.LimitExceeded,
                $"The script used more memory than its limit of {settings.MemoryLimitBytes / (1024 * 1024)} MiB and was stopped.",
                outcome);
        }

        if (outcome.TimedOut)
        {
            throw Failure(
                ErrorCode.Timeout,
                string.Create(CultureInfo.InvariantCulture, $"The script ran longer than its timeout of {timeout.TotalSeconds:0.###} s and was stopped."),
                outcome);
        }

        if (outcome.ExitCode != 0)
        {
            var end = outcome.ConsoleEnd.TrimEnd();
            throw Failure(
                ErrorCode.ScriptError,
                end.Length == 0
                    ? $"The Python script failed with exit code {outcome.ExitCode} and printed nothing."
                    : $"The Python script failed with exit code {outcome.ExitCode}. The end of its output:\n{end}",
                outcome);
        }

        if (output is not null && JsonSerializer.SerializeToUtf8Bytes(output).Length > limits.MaxOutputBytes)
        {
            throw Failure(ErrorCode.LimitExceeded, $"The value passed to localmcp.output() is larger than {limits.MaxOutputBytes} bytes.", outcome);
        }

        return new PythonRunResult(output, outcome.Console, outcome.ConsoleTruncated, outcome.ExitCode, _pythonVersion, packagesInstalled, (long)outcome.Elapsed.TotalMilliseconds);
    }

    private static LocalMcpException Failure(ErrorCode code, string message, JobProcessOutcome outcome)
    {
        var error = new LocalMcpException(code, message) { Details = new JsonObject { ["exit_code"] = outcome.ExitCode } };
        return ScriptFailure.WithConsole(error, outcome.Console, outcome.ConsoleTruncated);
    }

    /// <summary>Downloads uv when missing and installs CPython; the maintenance gate is held.</summary>
    private async Task InstallCoreAsync(CancellationToken cancellationToken)
    {
        SetState(PythonRuntimeState.Installing, null);
        try
        {
            Directory.CreateDirectory(Folders.Root);
            if (!File.Exists(Folders.UvExe))
            {
                await _downloader.DownloadAsync(Folders.UvExe, cancellationToken).ConfigureAwait(false);
            }

            var outcome = await RunMaintenanceAsync(InstallArguments, allowPythonDownloads: true, cancellationToken).ConfigureAwait(false);
            if (outcome.ExitCode != 0 || outcome.TimedOut || outcome.MemoryLimitHit)
            {
                LogUvFailed("python install", outcome.ExitCode, outcome.ConsoleEnd);
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Install.PythonFailed", PythonPins.PythonVersion, LastLine(outcome.ConsoleEnd));
            }

            var version = Detect() ?? throw CoreText.Error(ErrorCode.Internal, "Python.Install.PythonMissing", PythonPins.PythonVersion, Folders.CPython);
            SetState(PythonRuntimeState.Ready, null, version);
            InvalidateCacheSize();
        }
        catch (OperationCanceledException)
        {
            SetState(Detect() is { } version && File.Exists(Folders.UvExe) ? PythonRuntimeState.Ready : PythonRuntimeState.NotInstalled, null);
            throw;
        }
        catch (LocalMcpException ex)
        {
            SetState(PythonRuntimeState.Failed, ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            LogInstallFailed(ex);
            var error = CoreText.Error(ErrorCode.Internal, ex, "Python.Install.Failed", ex.Message);
            SetState(PythonRuntimeState.Failed, error.Message);
            throw error;
        }
    }

    private Task<JobProcessOutcome> RunMaintenanceAsync(IReadOnlyList<string> arguments, bool allowPythonDownloads, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folders.Temp);
        var spec = new JobProcessSpec(
            Folders.UvExe,
            arguments,
            Folders.Root,
            PythonEnvironment.Build(Folders, Folders.Temp, _proxy(), allowPythonDownloads),
            MaintenanceMemoryBytes,
            RunProcessLimit,
            MaintenanceTimeout,
            16 * 1024);
        return _runner.RunAsync(spec, cancellationToken);
    }

    /// <summary>The installed CPython of the pinned version (e.g. "3.14.10"), or null.</summary>
    private string? Detect()
    {
        if (!File.Exists(Folders.UvExe) || !Directory.Exists(Folders.CPython))
        {
            return null;
        }

        var prefix = $"cpython-{PythonPins.PythonVersion}.";
        Version? best = null;
        string? bestText = null;
        foreach (var directory in Directory.EnumerateDirectories(Folders.CPython))
        {
            var name = Path.GetFileName(directory);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(directory, "python.exe")))
            {
                continue;
            }

            var text = name.Split('-')[1];
            if (Version.TryParse(text, out var version) && (best is null || version > best))
            {
                (best, bestText) = (version, text);
            }
        }

        return bestText;
    }

    private void SetState(PythonRuntimeState state, string? problem, string? version = null)
    {
        lock (_lock)
        {
            _state = state;
            _problem = problem;
            if (version is not null)
            {
                _pythonVersion = version;
            }
            else if (state == PythonRuntimeState.NotInstalled)
            {
                _pythonVersion = PythonPins.PythonVersion;
            }
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BeginMaintenance()
    {
        lock (_lock)
        {
            if (_activeRuns > 0)
            {
                throw CoreText.Error(ErrorCode.Usage, "Python.Busy");
            }

            _maintenance = true;
        }
    }

    private void EndMaintenance()
    {
        lock (_lock)
        {
            _maintenance = false;
        }
    }

    private void InvalidateCacheSize()
    {
        lock (_lock)
        {
            _cacheKnown = false;
            if (!_cacheComputing)
            {
                _cacheBytes = null;
            }
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ComputeCacheSize()
    {
        long? size = null;
        try
        {
            size = 0;
            if (Directory.Exists(Folders.Cache))
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in new DirectoryInfo(Folders.Cache).EnumerateFiles("*", options))
                {
                    size += file.Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            size = null;
        }

        lock (_lock)
        {
            _cacheBytes = size;
            _cacheKnown = true;
            _cacheComputing = false;
            if (_disposed)
            {
                return;
            }
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_settings.Current.Enabled)
        {
            return;
        }

        CancellationTokenSource previous;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            previous = _runsStopped;
            _runsStopped = new CancellationTokenSource();
        }

        previous.Cancel();
    }

    /// <summary>Run folders and run environments an earlier app left behind (no run is active yet).</summary>
    private void DeleteLeftoverRuns()
    {
        if (Directory.Exists(Folders.Runs))
        {
            foreach (var directory in Directory.EnumerateDirectories(Folders.Runs))
            {
                TryDeleteDirectory(directory);
            }
        }

        DeleteScriptEnvironments("main");
    }

    /// <summary>
    /// Unpacked packages in uv's cache (<c>archive-v0</c>, one folder per downloaded wheel or
    /// built sdist). More after a run than before means the run downloaded packages; a run that
    /// only links cached ones into its environment adds none. Another run downloading at the same
    /// time can make this say yes when this run did not.
    /// </summary>
    private int CountArchives()
    {
        try
        {
            var archives = Path.Combine(Folders.Cache, "archive-v0");
            return Directory.Exists(archives) ? Directory.EnumerateFileSystemEntries(archives).Count() : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Deletes the environments uv made in its cache for the script whose file stem is <paramref name="stem"/>.</summary>
    private void DeleteScriptEnvironments(string stem)
    {
        var environments = Path.Combine(Folders.Cache, "environments-v2");
        try
        {
            if (!Directory.Exists(environments))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(environments, stem + "-*"))
            {
                TryDeleteDirectory(directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(ex, environments);
        }
    }

    private static string LastLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var last = lines.Length == 0 ? string.Empty : lines[^1];
        return last.Length <= 300 ? last : last[..300] + "...";
    }

    private static void DeleteDirectory(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                // Files of a process that just ended can stay locked for a moment.
                Thread.Sleep(100 * (attempt + 1));
            }
        }
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            DeleteDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(ex, path);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "uv {Command} failed with exit code {ExitCode}: {Output}")]
    private partial void LogUvFailed(string command, int exitCode, string output);

    [LoggerMessage(Level = LogLevel.Error, Message = "Installing Python failed.")]
    private partial void LogInstallFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A Python run could not be started.")]
    private partial void LogRunFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete {Path}.")]
    private partial void LogNotDeleted(Exception exception, string path);
}
