using System.Globalization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Worker;

/// <summary>How <see cref="WorkerScriptRunner"/> starts and supervises workers.</summary>
internal sealed record WorkerOptions
{
    /// <summary>File name of the worker, which the build copies next to the app.</summary>
    public const string ExecutableName = "LocalMcp.ScriptWorker.exe";

    /// <summary>Full path of the worker; defaults to <see cref="ExecutableName"/> in <see cref="AppContext.BaseDirectory"/>.</summary>
    public string ExecutablePath { get; init; } = Path.Combine(AppContext.BaseDirectory, ExecutableName);

    /// <summary>Engine the worker is asked to run (<see cref="WorkerEngines"/>). Tests select the probe engine.</summary>
    public string Engine { get; init; } = WorkerEngines.JavaScript;

    /// <summary>How long a worker may take to start and say hello; beyond it the run fails with INTERNAL.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Time past <see cref="ScriptLimits.Timeout"/> the worker gets to report the engine's own
    /// <c>TIMEOUT</c> before the app kills it.
    /// </summary>
    public TimeSpan TimeoutGrace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Managed heap allowed beyond <see cref="ScriptLimits.MaxMemoryBytes"/> (the runtime's and
    /// the engine's own objects). The worker's GC heap hard limit is the sum of both, so a script
    /// that outgrows the engine's memory limit gets an <see cref="OutOfMemoryException"/>, which
    /// the worker reports as <c>LIMIT_EXCEEDED</c>.
    /// </summary>
    public long ManagedHeadroomBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>
    /// Committed memory outside the GC heap: runtime, JIT, loaded assemblies, stacks. The job's
    /// hard cap is the GC heap limit plus this. A whole run of the worker with the probe engine
    /// peaks at about 8 MiB committed (measured by the worker tests, which also fail if a run
    /// gets near this value); the margin is for the JavaScript engine's code.
    /// </summary>
    public long NativeOverheadBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Called with the process id of each worker started (tests use it to check no worker is left behind).</summary>
    internal Action<int>? OnStarted { get; init; }

    /// <summary>Called after each run with measurements (tests and diagnostics).</summary>
    internal Action<WorkerRunStats>? OnFinished { get; init; }

    /// <summary>The worker's GC heap hard limit for a run.</summary>
    public long HeapLimitBytes(ScriptLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return limits.MaxMemoryBytes + ManagedHeadroomBytes;
    }

    /// <summary>The job object's committed-memory cap for a run.</summary>
    public ulong JobMemoryLimitBytes(ScriptLimits limits) => (ulong)(HeapLimitBytes(limits) + NativeOverheadBytes);

    /// <summary>
    /// The worker's whole environment, built from scratch: nothing from the app's environment
    /// is passed on except the Windows directory, so no secret or connection string can leak.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment(ScriptLimits limits)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows),

            // No debugger, profiler or EventPipe endpoint in the worker.
            ["DOTNET_EnableDiagnostics"] = "0",
            ["DOTNET_gcServer"] = "0",
            ["DOTNET_GCHeapHardLimit"] = HeapLimitBytes(limits).ToString("X", CultureInfo.InvariantCulture),
        };

        if (DotnetRoot() is { } root)
        {
            // A framework-dependent worker must find the same runtime the app runs on.
            env["DOTNET_ROOT"] = root;
        }

        return env;
    }

    /// <summary>The root of the shared .NET install the app runs on, or null for a self-contained app.</summary>
    private static string? DotnetRoot()
    {
        var coreLib = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(coreLib))
        {
            return null;
        }

        // <root>\shared\Microsoft.NETCore.App\<version>\System.Private.CoreLib.dll
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(coreLib)!, "..", "..", ".."));
        return Directory.Exists(Path.Combine(root, "host", "fxr")) ? root : null;
    }
}

/// <summary>Measurements of one worker run.</summary>
/// <param name="ProcessId">The worker's process id.</param>
/// <param name="StartMs">From starting the process to its hello.</param>
/// <param name="PeakMemoryBytes">Peak committed memory of the worker's job.</param>
/// <param name="MemoryLimitBytes">The job's cap.</param>
/// <param name="MemoryLimitHit">Whether the job reached its cap (and was killed for it).</param>
internal sealed record WorkerRunStats(int ProcessId, long StartMs, ulong PeakMemoryBytes, ulong MemoryLimitBytes, bool MemoryLimitHit);
