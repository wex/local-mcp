using System.Text.Json.Nodes;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Contracts;

/// <summary>
/// The user's Python settings (PLAN 7h), edited on the Scripts page and stored under
/// <c>AppPaths.SettingsDirectory</c>. Python is off until the user turns it on.
/// </summary>
public sealed record PythonSettings
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(30);
    public const long DefaultMemoryLimitBytes = 1024L * 1024 * 1024;
    public const long MinMemoryLimitBytes = 64L * 1024 * 1024;
    public const long MaxMemoryLimitBytes = 64L * 1024 * 1024 * 1024;
    public const int MaxAllowedPackages = 500;

    /// <summary>Whether agents on local clients may run Python. Remote clients never may.</summary>
    public bool Enabled { get; init; }

    /// <summary>Time cap of one run (waiting for approval excluded). 1 s to <see cref="MaxTimeout"/>.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>Committed memory cap of a run's job (uv, Python and anything they start).</summary>
    public long MemoryLimitBytes { get; init; } = DefaultMemoryLimitBytes;

    /// <summary>
    /// Project names (PEP 503 normalised: lower case, runs of <c>-_.</c> as <c>-</c>) a script may
    /// declare. Empty allows any package; the approval prompt shows them either way.
    /// </summary>
    public IReadOnlyList<string> AllowedPackages { get; init; } = [];

    /// <summary>Problems with these values, empty when they are valid.</summary>
    public IReadOnlyList<string> Check()
    {
        var problems = new List<string>();
        if (Timeout < TimeSpan.FromSeconds(1) || Timeout > MaxTimeout)
        {
            problems.Add(CoreText.Message("Python.TimeoutRange", (int)MaxTimeout.TotalMinutes));
        }

        if (MemoryLimitBytes is < MinMemoryLimitBytes or > MaxMemoryLimitBytes)
        {
            problems.Add(CoreText.Message("Python.MemoryRange"));
        }

        if (AllowedPackages is null)
        {
            problems.Add(CoreText.Message("Python.PackagesMissing"));
        }
        else if (AllowedPackages.Count > MaxAllowedPackages)
        {
            problems.Add(CoreText.Message("Python.PackagesTooMany", MaxAllowedPackages));
        }

        return problems;
    }
}

/// <summary>The stored <see cref="PythonSettings"/>; same file rules as the other settings stores.</summary>
public interface IPythonSettings
{
    PythonSettings Current { get; }

    /// <summary>Validates and stores; invalid values fail with <see cref="ErrorCode.Usage"/>.</summary>
    Task SaveAsync(PythonSettings settings, CancellationToken cancellationToken = default);

    event EventHandler? Changed;
}

/// <summary>Where the app-managed uv and Python stand.</summary>
public enum PythonRuntimeState
{
    NotInstalled,
    Installing,
    Ready,

    /// <summary>The last install or check failed; <see cref="PythonRuntimeStatus.Problem"/> says why.</summary>
    Failed,

    /// <summary>
    /// An older uv or CPython than the app's pins is installed (PLAN 7i). Runs are refused;
    /// <see cref="IPythonRuntime.InstallAsync"/> installs the pins and removes the old ones.
    /// </summary>
    UpdateNeeded,
}

/// <param name="UvVersion">The pinned uv version the app uses.</param>
/// <param name="PythonVersion">The installed managed CPython version, or the pinned one before it is installed.</param>
/// <param name="CacheBytes">Size of uv's package cache, or null when unknown.</param>
public sealed record PythonRuntimeStatus(PythonRuntimeState State, string UvVersion, string PythonVersion, long? CacheBytes, string? Problem = null);

/// <summary>What the PEP 723 block of a script declares (PLAN 7h).</summary>
/// <param name="Packages">The <c>dependencies</c> entries as written (PEP 508 requirement strings).</param>
/// <param name="PackageNames">Their project names, PEP 503 normalised.</param>
/// <param name="RequiresPython">The <c>requires-python</c> specifier, or null.</param>
public sealed record PythonScriptInfo(IReadOnlyList<string> Packages, IReadOnlyList<string> PackageNames, string? RequiresPython);

/// <param name="Source">The script, with its optional PEP 723 block.</param>
/// <param name="Args">The call's <c>args</c> (<c>localmcp.args</c>).</param>
/// <param name="Timeout">Already lowered by the call; at most the settings' value.</param>
public sealed record PythonRunRequest(string Source, IReadOnlyList<JsonNode?> Args, TimeSpan Timeout);

/// <param name="Output">What the script passed to <c>localmcp.output</c>, or null.</param>
/// <param name="Console">stdout and stderr together, capped like <c>run_js</c>'s console.</param>
/// <param name="PackagesInstalled">True when this run had to download and install packages first.</param>
public sealed record PythonRunResult(JsonNode? Output, string Console, bool ConsoleTruncated, int ExitCode, string PythonVersion, bool PackagesInstalled, long ElapsedMs);

/// <summary>
/// The app-managed Python (PLAN 7h, WP 10A): downloads the pinned uv (SHA-256 and signer
/// checked), installs the pinned CPython with uv into app-owned folders, and runs scripts with
/// <c>uv run --script</c> in a job object at Medium integrity with a minimal environment.
/// Approval is not its job; callers ask first.
/// </summary>
public interface IPythonRuntime
{
    PythonRuntimeStatus Status { get; }

    event EventHandler? StatusChanged;

    /// <summary>Downloads and installs what is missing, or the new pins when <see cref="PythonRuntimeState.UpdateNeeded"/> (removing the old ones); a no-op when ready. Failures leave <see cref="PythonRuntimeState.Failed"/> and throw <see cref="ErrorCode.ConnectionFailed"/> or <see cref="ErrorCode.Internal"/>.</summary>
    Task InstallAsync(CancellationToken cancellationToken);

    /// <summary>Removes and installs uv and Python again (the package cache stays).</summary>
    Task RepairAsync(CancellationToken cancellationToken);

    /// <summary>Empties uv's package cache; fails with <see cref="ErrorCode.Usage"/> while a run is active.</summary>
    Task ClearCacheAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Parses the PEP 723 block and checks it against the settings' allow-list. A malformed
    /// block, or a package not on a non-empty allow-list, fails with <see cref="ErrorCode.Usage"/>.
    /// </summary>
    PythonScriptInfo Inspect(string source);

    /// <summary>
    /// Runs the script in a fresh run folder (deleted afterwards), connected to
    /// <paramref name="host"/> through <see cref="IPythonHostBridge"/>. Failures: not enabled or
    /// not ready, <see cref="ErrorCode.Usage"/>; non-zero exit (an uncaught exception),
    /// <see cref="ErrorCode.ScriptError"/> with the console in <c>Details</c>; the time cap,
    /// <see cref="ErrorCode.Timeout"/>; the memory cap, <see cref="ErrorCode.LimitExceeded"/>;
    /// cancellation, <see cref="OperationCanceledException"/>. Every process of the run is
    /// killed in each case.
    /// </summary>
    Task<PythonRunResult> RunAsync(PythonRunRequest request, IScriptHost host, CancellationToken cancellationToken);
}

/// <summary>
/// The app's end of one run's connection to the <c>localmcp</c> module (PLAN 7h, WP 10B): a
/// named pipe for the current user only, with a random name and a per-run token that must
/// come first. Calls go to <see cref="IScriptHost"/>.
/// </summary>
public interface IPythonHostBridge : IAsyncDisposable
{
    /// <summary>The pipe's name (without <c>\\.\pipe\</c>), for <c>LOCALMCP_PIPE</c>.</summary>
    string PipeName { get; }

    /// <summary>The token, for <c>LOCALMCP_TOKEN</c>.</summary>
    string Token { get; }

    /// <summary>The folder holding the <c>localmcp</c> package, for <c>PYTHONPATH</c>.</summary>
    string ModuleDirectory { get; }

    /// <summary>What the script passed to <c>localmcp.output</c>, once the run has ended.</summary>
    JsonNode? Output { get; }
}

/// <summary>Starts a bridge for one run (WP 10B).</summary>
public interface IPythonHostBridgeFactory
{
    /// <param name="runFolder">The run's folder; <c>import_file</c> accepts files only inside it.</param>
    /// <param name="args">The call's <c>args</c>.</param>
    Task<IPythonHostBridge> StartAsync(IScriptHost host, string runFolder, IReadOnlyList<JsonNode?> args, CancellationToken cancellationToken);
}
