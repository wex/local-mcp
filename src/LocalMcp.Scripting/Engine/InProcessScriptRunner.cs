using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// <see cref="IScriptRunner"/> that runs <see cref="ScriptEngine"/> in the current process,
/// on a new thread with <see cref="ScriptEngine.RecommendedStackSize"/> of stack. For tests
/// and development only: it has none of the worker's isolation (no job object memory cap, no
/// process to kill), so it is deliberately not registered as the app's
/// <see cref="IScriptRunner"/>; WP 2F registers the worker-based one.
/// </summary>
public sealed class InProcessScriptRunner : IScriptRunner
{
    private readonly ScriptEngine _engine;

    public InProcessScriptRunner()
        : this(new ScriptEngine())
    {
    }

    public InProcessScriptRunner(ScriptEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public Task<ScriptResult> RunAsync(ScriptRequest request, IScriptHost host, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(host);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<ScriptResult>(cancellationToken);
        }

        var completion = new TaskCompletionSource<ScriptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(
            () =>
            {
                try
                {
                    completion.SetResult(_engine.Run(request, host, cancellationToken));
                }
                catch (OperationCanceledException e)
                {
                    completion.SetCanceled(e.CancellationToken);
                }
                catch (Exception e)
                {
                    completion.SetException(e);
                }
            },
            ScriptEngine.RecommendedStackSize)
        {
            IsBackground = true,
            Name = "local-mcp script",
        };
        thread.Start();
        return completion.Task;
    }
}
