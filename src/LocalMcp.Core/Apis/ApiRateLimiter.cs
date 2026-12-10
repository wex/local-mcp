namespace LocalMcp.Core.Apis;

/// <summary>
/// The per-source request rate (PLAN 7g): a token bucket on <see cref="TimeProvider"/> that
/// refills at <c>RequestsPerMinute / 60</c> per second and holds at most one second's worth
/// (at least one request), so no minute sees much more than the configured number. Shared by
/// every session. Thread-safe.
/// </summary>
/// <remarks>
/// A caller that has to wait reserves its slot (the bucket goes below zero), so waiting callers
/// are served in order; a caller that gives up before sending returns its slot with
/// <see cref="Refund"/>.
/// </remarks>
internal sealed class ApiRateLimiter
{
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private double _tokens;
    private long _stamp;
    private int _perMinute;

    public ApiRateLimiter(TimeProvider time, int perMinute)
    {
        _time = time;
        _perMinute = Math.Max(1, perMinute);
        _tokens = Capacity(_perMinute);
        _stamp = time.GetTimestamp();
    }

    /// <summary>
    /// Takes one request slot. Returns <see cref="TimeSpan.Zero"/> when one is free now, the time
    /// to wait when it is reserved for later, or null (nothing reserved) when that wait would be
    /// longer than <paramref name="maxWait"/>; <paramref name="wait"/> then says how long it would be.
    /// </summary>
    public TimeSpan? TryReserve(int perMinute, TimeSpan maxWait, out TimeSpan wait)
    {
        lock (_lock)
        {
            Refill(Math.Max(1, perMinute));
            if (_tokens >= 1)
            {
                _tokens -= 1;
                wait = TimeSpan.Zero;
                return wait;
            }

            wait = TimeSpan.FromSeconds((1 - _tokens) * 60.0 / _perMinute);
            if (wait > maxWait)
            {
                return null;
            }

            _tokens -= 1;
            return wait;
        }
    }

    /// <summary>Gives back a slot that was reserved but not used.</summary>
    public void Refund()
    {
        lock (_lock)
        {
            _tokens = Math.Min(Capacity(_perMinute), _tokens + 1);
        }
    }

    private static double Capacity(int perMinute) => Math.Max(1.0, perMinute / 60.0);

    private void Refill(int perMinute)
    {
        var now = _time.GetTimestamp();
        var elapsed = _time.GetElapsedTime(_stamp, now);
        _stamp = now;
        _perMinute = perMinute;
        _tokens = Math.Min(Capacity(perMinute), _tokens + (elapsed.TotalSeconds * perMinute / 60.0));
    }
}
