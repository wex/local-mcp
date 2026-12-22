using System.ComponentModel;
using System.Globalization;
using System.Net.NetworkInformation;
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
/// <para><b>State.</b> Read from disk when the runtime is created (<see cref="PythonInstallation"/>):
/// Ready when the pinned uv and CPython are there, UpdateNeeded when an install of other versions
/// is (runs are refused until the user installs the update), NotInstalled otherwise. One
/// install, repair or cache clean at a time; repair and cache clean are refused while a run is
/// active, and runs are refused while they work. The cache size is computed in the background
/// the first time the status is read after it may have changed; <see cref="StatusChanged"/>
/// reports it.</para>
/// <para><b>A moved folder</b> (PLAN 7j). A portable project's folder is renamed, copied to
/// another computer or handed on. Every check of an install (<see cref="CheckInstall"/>: when
/// the runtime is created and before an install) removes the links uv left under
/// <see cref="PythonFolders.CPython"/>, whose targets are absolute paths, and compares the place
/// in the install record (<see cref="PythonPlace"/>) with this one. In a new place the scripts'
/// environments in uv's cache are deleted (uv names them by path), and <c>uv.exe</c> must pass
/// the download's signature check again before it is run; if it does not, the state is Failed
/// and installing again replaces it. A record without a place (installs from before Wave 12)
/// counts as this place.</para>
/// <para><b>Updates.</b> <see cref="InstallAsync"/> on an older install downloads the new uv
/// into <see cref="PythonFolders.UvStaging"/>, lets it install the new CPython next to the old
/// one, and only then moves it over the old uv, writes the record and removes the old CPython
/// (<c>uv python uninstall</c>, or deleting its folder when that fails). The package cache stays.
/// A failure before the move leaves the old install as it was; the state is Failed, and the
/// problem says whether the old install is still intact.</para>
/// <para><b>Runs.</b> Each run gets a fresh folder under <c>runs\</c> holding the script as
/// <c>main-&lt;run id&gt;.py</c> (<see cref="ScriptName"/>)
/// (UTF-8 without a byte-order mark, line ends <c>\n</c>: the text <see cref="Pep723"/> read, so
/// uv sees the same block) and serving as TEMP; it is deleted afterwards, and leftovers of an
/// earlier app are deleted when the runtime starts. The time cap (<see cref="RunTimeCap"/>) is
/// wall-clock time from the start of uv minus the time the host's calls spent waiting for the
/// user's approval (<see cref="IScriptHost.ApprovalWait"/>, counted from the start of this run),
/// so installing a new package set and the host's database, API and workspace calls count; the
/// run ends anyway after the cap plus <see cref="RunTimeCap.CeilingMargin"/> of wall-clock
/// time.</para>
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

    /// <summary>uv's arguments for removing an older managed CPython after an update.</summary>
    public static IReadOnlyList<string> UninstallArguments(string version) => ["python", "uninstall", "--no-config", version];

    /// <summary>What an agent hears while the installed uv or CPython is older than the pins.</summary>
    public const string UpdateNeededMessage =
        "This version of local-mcp needs an update of its Python runtime (uv and CPython), which is not installed yet. The user can install it in the app (Scripts page, Python section).";

    /// <summary>Processes a run may have at once (uv, its launcher, Python, helpers).</summary>
    public const uint RunProcessLimit = 32;

    /// <summary>Where uv keeps the scripts' environments in its cache, each named from the script's path.</summary>
    internal const string EnvironmentsFolder = "environments-v2";

    private const int MessageConsoleBytes = 2048;
    private const ulong MaintenanceMemoryBytes = 4UL * 1024 * 1024 * 1024;
    private static readonly TimeSpan MaintenanceTimeout = TimeSpan.FromMinutes(15);

    private readonly IPythonSettings _settings;
    private readonly IUvDownloader _downloader;
    private readonly Func<IPythonHostBridgeFactory> _bridges;
    private readonly IJobProcessRunner _runner;
    private readonly Func<Uri?> _proxy;
    private readonly Func<bool> _networkAvailable;
    private readonly ILogger<PythonRuntime> _logger;
    private readonly PythonPlace _here;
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

    /// <summary>
    /// The uv in place must not be run: the folder is in a new place and uv either failed the
    /// signature check or is an older version, which the pinned signer says nothing about. An
    /// install replaces it. Set by <see cref="CheckInstall"/>, under the maintenance gate.
    /// </summary>
    private bool _uvDistrusted;

    public PythonRuntime(
        IPythonSettings settings,
        AppPaths paths,
        IUvDownloader downloader,
        Func<IPythonHostBridgeFactory> bridges,
        IJobProcessRunner runner,
        Func<Uri?> proxy,
        ILogger<PythonRuntime> logger,
        string? machineId = null,
        Func<bool>? networkAvailable = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(paths);
        _settings = settings;
        _downloader = downloader;
        _bridges = bridges;
        _runner = runner;
        _proxy = proxy;
        _networkAvailable = networkAvailable ?? NetworkInterface.GetIsNetworkAvailable;
        _logger = logger;
        Folders = PythonFolders.For(paths);
        _here = PythonPlace.Of(Folders, machineId ?? MachineIdentity.Current());

        DeleteLeftoverRuns();
        TryDeleteDirectory(Folders.UvStaging);
        (_state, _pythonVersion, _problem) = Assess(CheckInstall());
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
            var check = CheckInstall();
            if (check.Installed.IsCurrent && check.SignerProblem is null)
            {
                SetState(PythonRuntimeState.Ready, null, PythonPins.PythonVersion);
                return;
            }

            await InstallCoreAsync(check.Installed, cancellationToken, uvFailedCheck: check.SignerProblem is not null).ConfigureAwait(false);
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
                    DeleteDirectory(Folders.UvStaging);
                    DeleteDirectory(Folders.CPython);
                    if (File.Exists(Folders.InstallRecord))
                    {
                        File.Delete(Folders.InstallRecord);
                    }

                    _uvDistrusted = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var error = CoreText.Error(ErrorCode.Internal, ex, "Python.Install.NotRemoved", ex.Message);
                    SetState(PythonRuntimeState.Failed, error.Message);
                    throw error;
                }

                await InstallCoreAsync(PythonInstallation.Read(Folders), cancellationToken).ConfigureAwait(false);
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
                if (File.Exists(Folders.UvExe) && !_uvDistrusted)
                {
                    var outcome = await RunMaintenanceAsync(Folders.UvExe, CacheCleanArguments, allowPythonDownloads: false, cancellationToken).ConfigureAwait(false);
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
            case PythonRuntimeState.UpdateNeeded:
                throw new LocalMcpException(ErrorCode.Usage, UpdateNeededMessage);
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

        // The host may serve a whole session: only this run's waits count.
        var waitedBefore = host.ApprovalWait;
        var timeCap = RunTimeCap.WithoutApprovalWaits(timeout, () => host.ApprovalWait - waitedBefore);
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
                    PythonEnvironment.Build(Folders, runFolder, _proxy(), allowPythonDownloads: false, bridge, offline: !_networkAvailable()),
                    (ulong)settings.MemoryLimitBytes,
                    RunProcessLimit,
                    timeCap,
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

        if (outcome.TimeCheck is { } check)
        {
            throw Failure(ErrorCode.Timeout, TimeoutMessage(timeout, check), outcome);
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

    /// <summary>The TIMEOUT message: which limit ended the run, and how much was script time and how much approval waiting.</summary>
    internal static string TimeoutMessage(TimeSpan timeout, RunTimeCheck check)
    {
        var split = string.Create(
            CultureInfo.InvariantCulture,
            $"{Seconds(check.Counted)} s of script time and {Seconds(check.Uncounted)} s waiting for the user's approval, which does not count");
        return check.CeilingReached
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"The script was stopped after {Seconds(check.Elapsed)} s in all: a run may take at most its timeout of {Seconds(timeout)} s plus {RunTimeCap.CeilingMargin.TotalMinutes:0} minutes, however long it waits for approvals ({split}).")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"The script ran longer than its timeout of {Seconds(timeout)} s and was stopped ({split}).");
    }

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    private static LocalMcpException Failure(ErrorCode code, string message, JobProcessOutcome outcome)
    {
        var error = new LocalMcpException(code, message) { Details = new JsonObject { ["exit_code"] = outcome.ExitCode } };
        return ScriptFailure.WithConsole(error, outcome.Console, outcome.ConsoleTruncated);
    }

    /// <summary>
    /// Installs what <paramref name="installed"/> lacks of the pins; the maintenance gate is held.
    /// A missing uv is downloaded into place. An older uv is replaced only after the new one
    /// (downloaded into <see cref="PythonFolders.UvStaging"/>) has installed the new CPython next
    /// to the old one, so a failure before that leaves the old install as it was. Older CPython
    /// versions are removed at the end. A uv that must not be run (<see cref="_uvDistrusted"/>) is
    /// replaced the same way, whatever its version. Whatever happens, no link is left under
    /// <see cref="PythonFolders.CPython"/>.
    /// </summary>
    /// <param name="uvFailedCheck">The uv in place failed the signature check, so a failure here does not call the old install intact.</param>
    private async Task InstallCoreAsync(PythonInstallation installed, CancellationToken cancellationToken, bool uvFailedCheck = false)
    {
        SetState(PythonRuntimeState.Installing, null);
        var previous = installed.IsInstalled && !uvFailedCheck ? installed : null;
        var replaceUv = installed.HasUv && (_uvDistrusted || !string.Equals(installed.UvVersion, PythonPins.UvVersion, StringComparison.Ordinal));
        var uv = replaceUv ? Folders.StagedUvExe : Folders.UvExe;
        var uvReplaced = false;
        try
        {
            Directory.CreateDirectory(Folders.Root);
            if (replaceUv || !installed.HasUv)
            {
                DeleteDirectory(Folders.UvStaging);
                await _downloader.DownloadAsync(uv, cancellationToken).ConfigureAwait(false);
                if (!replaceUv)
                {
                    // The record always names the uv that is in place, and it was just checked here.
                    PythonInstallation.Write(Folders, PythonPins.UvVersion, installed.RecordedPython, _here);
                }
            }

            var outcome = await RunMaintenanceAsync(uv, InstallArguments, allowPythonDownloads: true, cancellationToken).ConfigureAwait(false);
            if (outcome.ExitCode != 0 || outcome.TimedOut || outcome.MemoryLimitHit)
            {
                LogUvFailed("python install", outcome.ExitCode, outcome.ConsoleEnd);
                throw CoreText.Error(ErrorCode.ConnectionFailed, "Python.Install.PythonFailed", PythonPins.PythonVersion, LastLine(outcome.ConsoleEnd));
            }

            if (!PythonInstallation.Read(Folders).PythonVersions.Contains(PythonPins.PythonVersion, StringComparer.Ordinal))
            {
                throw CoreText.Error(ErrorCode.Internal, "Python.Install.PythonMissing", PythonPins.PythonVersion, Folders.CPython);
            }

            if (replaceUv)
            {
                Directory.CreateDirectory(Folders.Uv);
                File.Move(uv, Folders.UvExe, overwrite: true);
                uvReplaced = true;
                TryDeleteDirectory(Folders.UvStaging);
            }

            PythonInstallation.Write(Folders, PythonPins.UvVersion, PythonPins.PythonVersion, _here);
            _uvDistrusted = false;
            await RemoveOlderPythonsAsync().ConfigureAwait(false);
            RemoveLinks();
            SetState(PythonRuntimeState.Ready, null, PythonPins.PythonVersion);
            InvalidateCacheSize();
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(Folders.UvStaging);
            var (state, version, problem) = Assess(CheckInstall());
            SetState(state, problem, version);
            throw;
        }
        catch (LocalMcpException ex)
        {
            TryDeleteDirectory(Folders.UvStaging);
            RemoveLinks();
            throw Fail(ex, previous, uvReplaced);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            LogInstallFailed(ex);
            TryDeleteDirectory(Folders.UvStaging);
            RemoveLinks();
            throw Fail(CoreText.Error(ErrorCode.Internal, ex, "Python.Install.Failed", ex.Message), previous, uvReplaced);
        }
    }

    /// <summary>
    /// Sets Failed with <paramref name="error"/>. After a failed update the problem also says
    /// whether the previous install is still intact (its uv untouched and its CPython there).
    /// </summary>
    private LocalMcpException Fail(LocalMcpException error, PythonInstallation? previous, bool uvReplaced)
    {
        if (previous is not null)
        {
            var now = PythonInstallation.Read(Folders);
            var intact = !uvReplaced && now.HasUv && previous.CurrentPython is { } old && now.PythonVersions.Contains(old, StringComparer.Ordinal);
            error = intact
                ? CoreText.Error(error.Code, error, "Python.Update.FailedOldIntact", PythonPins.UvVersion, PythonPins.PythonVersion, error.Message, previous.UvVersion ?? "?", previous.CurrentPython)
                : CoreText.Error(error.Code, error, "Python.Update.FailedOldBroken", PythonPins.UvVersion, PythonPins.PythonVersion, error.Message);
        }

        SetState(PythonRuntimeState.Failed, error.Message);
        return error;
    }

    /// <summary>
    /// Removes every managed CPython but the pinned one, after an install: with
    /// <c>uv python uninstall</c>, and by deleting its folder when uv left it. Best effort, and
    /// not cancelled: the install is already complete.
    /// </summary>
    private async Task RemoveOlderPythonsAsync()
    {
        foreach (var version in PythonInstallation.Read(Folders).PythonVersions)
        {
            if (string.Equals(version, PythonPins.PythonVersion, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var outcome = await RunMaintenanceAsync(Folders.UvExe, UninstallArguments(version), allowPythonDownloads: false, CancellationToken.None).ConfigureAwait(false);
                if (outcome.ExitCode != 0 || outcome.TimedOut || outcome.MemoryLimitHit)
                {
                    LogUvFailed("python uninstall", outcome.ExitCode, outcome.ConsoleEnd);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                LogUninstallFailed(ex, version);
            }

            foreach (var folder in PythonInstallation.FoldersOf(Folders.CPython, version))
            {
                TryDeleteDirectory(folder);
            }
        }
    }

    /// <summary>
    /// Removes every link (junction or symbolic link) directly under the CPython folder: the
    /// link itself, never what it points to. <c>uv python install</c> leaves a minor-version
    /// junction (<c>cpython-3.14-windows-x86_64-none</c>) whose target is the absolute path of the
    /// patch version's folder. Runs name the full version and do not use it; after the folder
    /// moves it points nowhere, and copying or zipping the folder then fails on it (PLAN 7j).
    /// </summary>
    private void RemoveLinks()
    {
        try
        {
            var root = new DirectoryInfo(Folders.CPython);
            if (!root.Exists)
            {
                return;
            }

            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                try
                {
                    if (PythonInstallation.IsLink(entry))
                    {
                        // Not recursive: on a link this removes the link and leaves its target alone.
                        entry.Delete();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogNotDeleted(ex, entry.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(ex, Folders.CPython);
        }
    }

    /// <summary>
    /// Looks at what is installed, as every caller that is about to trust it must: removes the
    /// links under the CPython folder, and notices a new place (the remarks say what follows).
    /// Called when the runtime is created and under the maintenance gate.
    /// </summary>
    private InstallCheck CheckInstall()
    {
        RemoveLinks();
        var installed = PythonInstallation.Read(Folders);
        if (installed.Place is not { } recorded)
        {
            // A record from before Wave 12, or none: this place. Say so for the next time.
            _uvDistrusted = false;
            if (installed.HasUv)
            {
                RecordPlace(installed);
            }

            return new InstallCheck(installed, null);
        }

        if (recorded.IsSameAs(_here))
        {
            _uvDistrusted = false;
            return new InstallCheck(installed, null);
        }

        LogNewPlace(recorded.Folder, _here.Folder);
        bool idle;
        lock (_lock)
        {
            idle = _activeRuns == 0;
        }

        if (idle)
        {
            // uv names a script's environment by the script's path, so the old ones are only left over.
            TryDeleteDirectory(Path.Combine(Folders.Cache, EnvironmentsFolder));
        }

        if (!installed.HasUv)
        {
            // Nothing to run; an install downloads uv and records this place.
            _uvDistrusted = false;
            return new InstallCheck(installed, null);
        }

        if (!string.Equals(installed.UvVersion, PythonPins.UvVersion, StringComparison.Ordinal))
        {
            // The pinned signer is the pinned version's. The update replaces this uv without running it.
            _uvDistrusted = true;
            return new InstallCheck(installed, null);
        }

        if (_downloader.CheckSigner(Folders.UvExe) is { } reason)
        {
            _uvDistrusted = true;
            LogUvFailedCheck(reason);
            return new InstallCheck(installed, CoreText.Message("Python.Moved.SignatureFailed", reason));
        }

        _uvDistrusted = false;
        RecordPlace(installed);
        return new InstallCheck(installed, null);
    }

    /// <summary>Writes this place into the install record, keeping its versions. A damaged record is left for the next install.</summary>
    private void RecordPlace(PythonInstallation installed)
    {
        if (installed.UvVersion is not { } uv)
        {
            return;
        }

        try
        {
            PythonInstallation.Write(Folders, uv, installed.RecordedPython, _here);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogPlaceNotRecorded(ex, Folders.InstallRecord);
        }
    }

    /// <summary>What <see cref="CheckInstall"/> found: the install, and why its uv failed the signature check in a new place, or null.</summary>
    private readonly record struct InstallCheck(PythonInstallation Installed, string? SignerProblem);

    private Task<JobProcessOutcome> RunMaintenanceAsync(string uv, IReadOnlyList<string> arguments, bool allowPythonDownloads, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folders.Temp);
        var spec = new JobProcessSpec(
            uv,
            arguments,
            Folders.Root,
            PythonEnvironment.Build(Folders, Folders.Temp, _proxy(), allowPythonDownloads),
            MaintenanceMemoryBytes,
            RunProcessLimit,
            RunTimeCap.Fixed(MaintenanceTimeout),
            16 * 1024);
        return _runner.RunAsync(spec, cancellationToken);
    }

    /// <summary>The state, the CPython version to show and the problem for a checked install: Failed while its uv must be replaced.</summary>
    private static (PythonRuntimeState State, string PythonVersion, string? Problem) Assess(InstallCheck check) =>
        check.SignerProblem is { } problem
            ? (PythonRuntimeState.Failed, check.Installed.CurrentPython ?? PythonPins.PythonVersion, problem)
            : Assess(check.Installed);

    /// <summary>The state, the CPython version to show and the problem for what is installed.</summary>
    private static (PythonRuntimeState State, string PythonVersion, string? Problem) Assess(PythonInstallation installed)
    {
        if (installed.IsCurrent)
        {
            return (PythonRuntimeState.Ready, PythonPins.PythonVersion, null);
        }

        if (!installed.IsInstalled || installed.CurrentPython is not { } python)
        {
            return (PythonRuntimeState.NotInstalled, PythonPins.PythonVersion, null);
        }

        return (
            PythonRuntimeState.UpdateNeeded,
            python,
            CoreText.Message("Python.Update.Needed", installed.UvVersion ?? "?", python, PythonPins.UvVersion, PythonPins.PythonVersion));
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
        var environments = Path.Combine(Folders.Cache, EnvironmentsFolder);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Removing the older Python {Version} failed.")]
    private partial void LogUninstallFailed(Exception exception, string version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Installing Python failed.")]
    private partial void LogInstallFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A Python run could not be started.")]
    private partial void LogRunFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete {Path}.")]
    private partial void LogNotDeleted(Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "The Python folder was last used as {Recorded} and is now {Here}, or the account or computer changed: clearing the scripts' environments and checking uv again.")]
    private partial void LogNewPlace(string recorded, string here);

    [LoggerMessage(Level = LogLevel.Error, Message = "uv failed the signature check in its new place: {Reason}")]
    private partial void LogUvFailedCheck(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not write {Path}.")]
    private partial void LogPlaceNotRecorded(Exception exception, string path);
}
