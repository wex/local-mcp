using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Clients;

/// <summary>
/// The pairing window (decision 0001, 4.4), in memory: it never survives a restart, so a
/// window the user forgot about closes with the app.
/// </summary>
public sealed class PairingWindow : IPairingWindow, IDisposable
{
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private DateTimeOffset? _closesAt;

    public PairingWindow(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _closesAt is { } at && at > _time.GetUtcNow();
            }
        }
    }

    public DateTimeOffset? ClosesAt
    {
        get
        {
            lock (_gate)
            {
                return _closesAt is { } at && at > _time.GetUtcNow() ? at : null;
            }
        }
    }

    public event EventHandler? Changed;

    public void Open(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "The pairing window must be open for a positive time.");
        }

        if (duration > IPairingWindow.DefaultDuration)
        {
            duration = IPairingWindow.DefaultDuration;
        }

        lock (_gate)
        {
            _timer?.Dispose();
            _closesAt = _time.GetUtcNow() + duration;
            _timer = _time.CreateTimer(_ => Close(), null, duration, Timeout.InfiniteTimeSpan);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Close()
    {
        lock (_gate)
        {
            if (_closesAt is null)
            {
                return;
            }

            _timer?.Dispose();
            _timer = null;
            _closesAt = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
