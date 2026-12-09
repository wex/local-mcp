using LocalMcp.Core.Contracts;
using LocalMcp.Scripting.Engine;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// The engines a worker can run, by the name in the <c>run</c> message. The app always asks for
/// <see cref="JavaScript"/>; only tests ask for <see cref="Probe"/>.
/// </summary>
internal static class WorkerEngines
{
    /// <summary>The SPEC 9.1 JavaScript engine (WP 2E).</summary>
    public const string JavaScript = "javascript";

    /// <summary>The deterministic stand-in engine the worker tests drive (<see cref="ProbeEngine"/>).</summary>
    public const string Probe = "probe";

    public static IScriptEngine? Create(string name) => name switch
    {
        // WP 2E's Jint engine, run on its own thread with the stack it needs.
        JavaScript => new JintEngine(),
        Probe => new ProbeEngine(),
        _ => null,
    };

    /// <summary>Adapts <see cref="InProcessScriptRunner"/> (a 16 MB-stack thread running <see cref="ScriptEngine"/>) to the worker's seam.</summary>
    private sealed class JintEngine : IScriptEngine
    {
        private readonly InProcessScriptRunner _runner = new();

        public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken) =>
            _runner.RunAsync(request, host, cancellationToken);
    }
}
