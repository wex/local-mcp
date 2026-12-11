using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Testing;

/// <summary>An <see cref="IPythonSettings"/> in memory (PLAN 7h, step 10-0).</summary>
public sealed class InMemoryPythonSettings : IPythonSettings
{
    public InMemoryPythonSettings(PythonSettings? settings = null) => Current = settings ?? new PythonSettings();

    public PythonSettings Current { get; private set; }

    public event EventHandler? Changed;

    public Task SaveAsync(PythonSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var problems = settings.Check();
        if (problems.Count > 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", problems));
        }

        Current = settings;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

/// <summary>
/// An <see cref="IPythonRuntime"/> that runs nothing: <see cref="OnRun"/> answers, every run is
/// recorded, and the state is set by the test. <see cref="Inspect"/> reads <c>dependencies</c>
/// lines of the form <c># dependencies = ["a", "b"]</c> only.
/// </summary>
public sealed class FakePythonRuntime : IPythonRuntime
{
    private readonly ConcurrentQueue<PythonRunRequest> _runs = new();
    private PythonRuntimeStatus _status = new(PythonRuntimeState.Ready, "0.0.0-test", "3.14.0", 0);

    public PythonRuntimeStatus Status
    {
        get => _status;
        set
        {
            _status = value;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? StatusChanged;

    /// <summary>Answers a run; the default returns no output and exit code 0. It may call the host.</summary>
    public Func<PythonRunRequest, IScriptHost, CancellationToken, Task<PythonRunResult>> OnRun { get; set; } =
        (_, _, _) => Task.FromResult(new PythonRunResult(null, string.Empty, false, 0, "3.14.0", false, 1));

    public IReadOnlyList<PythonRunRequest> Runs => _runs.ToArray();

    public int Installs { get; private set; }

    public Task InstallAsync(CancellationToken cancellationToken)
    {
        Installs++;
        Status = Status with { State = PythonRuntimeState.Ready, Problem = null };
        return Task.CompletedTask;
    }

    public Task RepairAsync(CancellationToken cancellationToken) => InstallAsync(cancellationToken);

    public Task ClearCacheAsync(CancellationToken cancellationToken)
    {
        Status = Status with { CacheBytes = 0 };
        return Task.CompletedTask;
    }

    public PythonScriptInfo Inspect(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var line = source.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# dependencies", StringComparison.Ordinal));
        if (line is null)
        {
            return new PythonScriptInfo([], [], null);
        }

        var array = JsonNode.Parse(line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..])!.AsArray();
        var packages = array.Select(n => n!.GetValue<string>()).ToList();
        var names = packages.Select(p => new string(p.TakeWhile(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray()).ToLowerInvariant()).ToList();
        return new PythonScriptInfo(packages, names, null);
    }

    public Task<PythonRunResult> RunAsync(PythonRunRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Status.State != PythonRuntimeState.Ready)
        {
            throw new LocalMcpException(ErrorCode.Usage, "Python is not ready.");
        }

        _runs.Enqueue(request);
        return OnRun(request, host, cancellationToken);
    }
}
