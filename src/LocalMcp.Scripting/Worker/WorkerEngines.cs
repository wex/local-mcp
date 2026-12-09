using LocalMcp.Core.Contracts;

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
        // Integration 2: replace with WP 2E's Jint engine (adapted to IScriptEngine if needed).
        JavaScript => new UnavailableEngine(),
        Probe => new ProbeEngine(),
        _ => null,
    };

    /// <summary>Stands in for the JavaScript engine until WP 2E's engine is merged.</summary>
    private sealed class UnavailableEngine : IScriptEngine
    {
        public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken) =>
            throw new LocalMcpException(ErrorCode.Internal, "The JavaScript engine is not part of this build.");
    }
}
