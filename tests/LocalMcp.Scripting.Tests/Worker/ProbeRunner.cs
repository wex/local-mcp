using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Worker;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Scripting.Tests.Worker;

/// <summary>
/// The real <see cref="WorkerScriptRunner"/> starting the real worker executable with the probe
/// engine. Records every worker it starts so a test can check none is left behind.
/// </summary>
internal sealed class ProbeRunner
{
    private readonly ConcurrentQueue<int> _started = new();
    private readonly ConcurrentQueue<WorkerRunStats> _stats = new();

    public ProbeRunner(Func<WorkerOptions, WorkerOptions>? configure = null)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The script worker runs on Windows only.");
        var options = new WorkerOptions
        {
            Engine = WorkerEngines.Probe,
            TimeoutGrace = TimeSpan.FromMilliseconds(500),
            OnStarted = _started.Enqueue,
            OnFinished = _stats.Enqueue,
        };
        Options = configure?.Invoke(options) ?? options;
        Runner = new WorkerScriptRunner(Options, TimeProvider.System, NullLogger<WorkerScriptRunner>.Instance);
    }

    public WorkerOptions Options { get; }

    public WorkerScriptRunner Runner { get; }

    public IReadOnlyList<int> Started => _started.ToArray();

    public IReadOnlyList<WorkerRunStats> Stats => _stats.ToArray();

    /// <summary>Small limits so the limit tests run quickly.</summary>
    public static ScriptLimits SmallLimits { get; } = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxMemoryBytes = 32L * 1024 * 1024,
    };

    public static string Steps(params JsonObject[] steps) => new JsonArray(steps.Select(s => (JsonNode)s).ToArray()).ToJsonString();

    public static JsonObject Op(string op, params (string Name, JsonNode? Value)[] fields)
    {
        var step = new JsonObject { ["op"] = op };
        foreach (var (name, value) in fields)
        {
            step[name] = value;
        }

        return step;
    }

    public Task<ScriptResult> RunAsync(
        string source,
        IScriptHost? host = null,
        ScriptLimits? limits = null,
        IReadOnlyList<JsonNode?>? args = null,
        CancellationToken cancellationToken = default) =>
        Runner.RunAsync(new ScriptRequest(source, args ?? [], limits ?? SmallLimits), host ?? new Testing.FakeScriptHost(), cancellationToken);

    /// <summary>Asserts every worker this runner started has exited.</summary>
    public void AssertNoWorkerLeft()
    {
        Assert.NotEmpty(Started);
        foreach (var pid in Started)
        {
            Assert.False(IsRunning(pid), $"Worker {pid} is still running.");
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.StartsWith("LocalMcp.ScriptWorker", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // no such process
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
