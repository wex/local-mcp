using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Runtime;

/// <summary>Thread-safe <see cref="IPauseState"/>.</summary>
public sealed class PauseState : IPauseState, IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource _running = new();
    private bool _paused;

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _paused;
            }
        }
    }

    public CancellationToken RunningToken
    {
        get
        {
            lock (_gate)
            {
                return _running.Token;
            }
        }
    }

    public event EventHandler? Changed;

    public void Pause()
    {
        CancellationTokenSource toCancel;
        lock (_gate)
        {
            if (_paused)
            {
                return;
            }

            _paused = true;
            toCancel = _running;
        }

        toCancel.Cancel();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Resume()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            if (!_paused)
            {
                return;
            }

            _paused = false;
            old = _running;
            _running = new CancellationTokenSource();
        }

        old.Dispose();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _running.Dispose();
        }
    }
}
