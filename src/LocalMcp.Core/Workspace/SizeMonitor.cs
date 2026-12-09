namespace LocalMcp.Core.Workspace;

/// <summary>
/// The size-cap rule for one call: it fails when it grows the workspace file (plus WAL) and
/// the result is above the cap. DuckDB never shrinks its file but reuses freed blocks, so a
/// workspace that is above the cap (after dropping tables, or a small overshoot) can still run
/// anything that does not grow it, such as queries and DROP TABLE.
/// </summary>
internal readonly record struct SizeGuard(long Cap, long Start)
{
    public bool Exceeded(long size) => size > Cap && size > Start;
}

/// <summary>
/// Polls the workspace size while a statement runs and trips <c>exceeded</c> (which interrupts
/// the statement) once the guard says the cap is reached.
/// </summary>
internal sealed class SizeMonitor : IDisposable
{
    private readonly DuckDbWorkspace _workspace;
    private readonly SizeGuard _guard;
    private readonly CancellationTokenSource _exceeded;
    private readonly ITimer _timer;
    private int _tripped;

    private SizeMonitor(DuckDbWorkspace workspace, SizeGuard guard, CancellationTokenSource exceeded)
    {
        _workspace = workspace;
        _guard = guard;
        _exceeded = exceeded;
        var interval = workspace.Settings.SizePollInterval;
        _timer = workspace.Time.CreateTimer(_ => Check(), null, interval, interval);
    }

    public static SizeMonitor Start(DuckDbWorkspace workspace, SizeGuard guard, CancellationTokenSource exceeded) =>
        new(workspace, guard, exceeded);

    public void Dispose() => _timer.Dispose();

    private void Check()
    {
        if (!_guard.Exceeded(_workspace.SizeBytes) || Interlocked.Exchange(ref _tripped, 1) == 1)
        {
            return;
        }

        try
        {
            _exceeded.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The call already finished.
        }
    }
}
