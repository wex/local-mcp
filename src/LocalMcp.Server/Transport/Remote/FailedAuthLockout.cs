using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>
/// Locks the remote listener for a while after a burst of failed authentications (decision
/// 0001, 4.3): <see cref="MaxFailures"/> wrong credentials within <see cref="Window"/> lock it
/// for <see cref="LockDuration"/>. Behind a tunnel every request comes from the tunnel agent, so
/// the lock is for the whole listener, not per address. A request without any credential (the
/// first, discovery request of an OAuth client) is not a failure. The thresholds are settings
/// (<see cref="RemoteAccessOptions.MaxFailedAuth"/> and the two after it) and change live through
/// <see cref="Configure"/>. Thread-safe.
/// </summary>
internal sealed class FailedAuthLockout
{
    public const int DefaultMaxFailures = RemoteAccessOptions.DefaultMaxFailedAuth;

    public static readonly TimeSpan DefaultWindow = RemoteAccessOptions.DefaultFailedAuthWindow;

    public static readonly TimeSpan DefaultLockDuration = RemoteAccessOptions.DefaultLockDuration;

    private readonly TimeProvider _time;
    private readonly Queue<DateTimeOffset> _failures = new();
    private readonly Lock _lock = new();
    private DateTimeOffset? _lockedUntil;
    private int _maxFailures;
    private TimeSpan _window;
    private TimeSpan _lockDuration;

    public FailedAuthLockout(TimeProvider time, int maxFailures = DefaultMaxFailures, TimeSpan? window = null, TimeSpan? lockDuration = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        Configure(maxFailures, window ?? DefaultWindow, lockDuration ?? DefaultLockDuration);
    }

    public int MaxFailures
    {
        get
        {
            lock (_lock)
            {
                return _maxFailures;
            }
        }
    }

    public TimeSpan Window
    {
        get
        {
            lock (_lock)
            {
                return _window;
            }
        }
    }

    public TimeSpan LockDuration
    {
        get
        {
            lock (_lock)
            {
                return _lockDuration;
            }
        }
    }

    /// <summary>
    /// Changes the thresholds without a restart. Failures already counted stay and are judged by
    /// the new values at the next failure; a lock already running keeps its end.
    /// </summary>
    public void Configure(int maxFailures, TimeSpan window, TimeSpan lockDuration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFailures, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lockDuration, TimeSpan.Zero);
        lock (_lock)
        {
            _maxFailures = maxFailures;
            _window = window;
            _lockDuration = lockDuration;
        }
    }

    /// <summary>Raised when a lock starts, on the thread that recorded the failure.</summary>
    public event EventHandler? Locked;

    /// <summary>When the current lock ends, or null when the listener is not locked.</summary>
    public DateTimeOffset? LockedUntil
    {
        get
        {
            lock (_lock)
            {
                return CurrentLock(_time.GetUtcNow());
            }
        }
    }

    /// <summary>Whether requests are refused now; <paramref name="retryAfter"/> is how long for.</summary>
    public bool IsLocked(out TimeSpan retryAfter)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (CurrentLock(now) is { } until)
            {
                retryAfter = until - now;
                return true;
            }

            retryAfter = TimeSpan.Zero;
            return false;
        }
    }

    /// <summary>Records a failed authentication; returns true when it started a lock.</summary>
    public bool RecordFailure()
    {
        bool started;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (CurrentLock(now) is not null)
            {
                return false;
            }

            _failures.Enqueue(now);
            while (_failures.Count > 0 && now - _failures.Peek() >= _window)
            {
                _failures.Dequeue();
            }

            started = _failures.Count >= _maxFailures;
            if (started)
            {
                _failures.Clear();
                _lockedUntil = now + _lockDuration;
            }
        }

        if (started)
        {
            Locked?.Invoke(this, EventArgs.Empty);
        }

        return started;
    }

    private DateTimeOffset? CurrentLock(DateTimeOffset now)
    {
        if (_lockedUntil is { } until && now >= until)
        {
            _lockedUntil = null;
        }

        return _lockedUntil;
    }
}
