using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Worker;

/// <summary>
/// What the worker process runs a script with: an in-process engine (WP 2E's Jint engine,
/// <see cref="ProbeEngine"/> in tests). Runs inside the worker only, so it may block and may be
/// killed at any point.
/// </summary>
/// <remarks>
/// <para>Same shape as <see cref="IScriptRunner"/> and the same failure modes: errors are
/// <see cref="LocalMcpException"/> (<see cref="ErrorCode.ScriptError"/>,
/// <see cref="ErrorCode.Timeout"/>, <see cref="ErrorCode.LimitExceeded"/>, ...). The worker
/// also maps <see cref="OutOfMemoryException"/> and <see cref="InsufficientExecutionStackException"/>
/// to <see cref="ErrorCode.LimitExceeded"/>.</para>
/// <para>The <c>host</c> forwards each call to the app over the pipe. Its tasks
/// complete synchronously (the call is made on the calling thread), so an engine may call
/// <c>GetAwaiter().GetResult()</c> on them. Host errors are <see cref="LocalMcpException"/>
/// carrying the app's code.</para>
/// <para>The token is never cancelled: the app stops a run by killing the worker.</para>
/// </remarks>
internal interface IScriptEngine
{
    Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken);
}
