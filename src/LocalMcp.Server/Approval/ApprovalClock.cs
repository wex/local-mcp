namespace LocalMcp.Server.Approval;

/// <summary>
/// Measures how long the calls of one script host have waited for the user's answer to an
/// approval prompt (PLAN 7i, <see cref="Core.Contracts.IScriptHost.ApprovalWait"/>): the
/// <see cref="WriteGate"/> and <see cref="PendingWriteApprovals"/> open a wait with
/// <see cref="Begin"/> around the time they wait for an answer, and only that time counts, never
/// the checks before it or the query or request after it. Thread-safe; on a
/// <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// Waits that overlap (a script that makes calls from several threads) count once: the total is
/// the time during which at least one wait was open, so it never exceeds the wall-clock time.
/// </remarks>
internal sealed class ApprovalClock
{
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private TimeSpan _closed;
    private int _open;
    private long _openedAt;

    public ApprovalClock(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <summary>The time spent waiting so far, including a wait in progress.</summary>
    public TimeSpan Total
    {
        get
        {
            lock (_lock)
            {
                return _open > 0 ? _closed + _time.GetElapsedTime(_openedAt) : _closed;
            }
        }
    }

    /// <summary>Whether a wait is in progress.</summary>
    public bool IsWaiting
    {
        get
        {
            lock (_lock)
            {
                return _open > 0;
            }
        }
    }

    /// <summary>Starts a wait; disposing the result ends it (once, however often it is disposed).</summary>
    public IDisposable Begin()
    {
        lock (_lock)
        {
            if (_open++ == 0)
            {
                _openedAt = _time.GetTimestamp();
            }
        }

        return new Wait(this);
    }

    private void End()
    {
        lock (_lock)
        {
            if (--_open == 0)
            {
                _closed += _time.GetElapsedTime(_openedAt);
            }
        }
    }

    private sealed class Wait(ApprovalClock clock) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                clock.End();
            }
        }
    }
}
