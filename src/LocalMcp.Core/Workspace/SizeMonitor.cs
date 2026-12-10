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
/// Polls a size while a statement runs (the workspace's, or the file a save writes) and trips
/// <c>exceeded</c> (which interrupts the statement) once the guard says the cap is reached.
/// </summary>
internal sealed class SizeMonitor : IDisposable
{
    private readonly Func<long> _size;
    private readonly SizeGuard _guard;
    private readonly CancellationTokenSource _exceeded;
    private readonly ITimer _timer;
    private int _tripped;

    private SizeMonitor(DuckDbWorkspace workspace, Func<long> size, SizeGuard guard, CancellationTokenSource exceeded)
    {
        _size = size;
        _guard = guard;
        _exceeded = exceeded;
        var interval = workspace.Settings.SizePollInterval;
        _timer = workspace.Time.CreateTimer(_ => Check(), null, interval, interval);
    }

    /// <summary>Watches the workspace's own file.</summary>
    public static SizeMonitor Start(DuckDbWorkspace workspace, SizeGuard guard, CancellationTokenSource exceeded) =>
        new(workspace, () => workspace.SizeBytes, guard, exceeded);

    /// <summary>Watches <paramref name="size"/>, on the workspace's timer settings.</summary>
    public static SizeMonitor Start(DuckDbWorkspace workspace, Func<long> size, SizeGuard guard, CancellationTokenSource exceeded) =>
        new(workspace, size, guard, exceeded);

    public void Dispose() => _timer.Dispose();

    private void Check()
    {
        if (!_guard.Exceeded(_size()) || Interlocked.Exchange(ref _tripped, 1) == 1)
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
