using Jint;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// The script's own time limit (SPEC 9.1): wall-clock time while the script runs, with the
/// time spent waiting in host calls left out. A host call can wait for a slow query or for the
/// user to answer an approval prompt (up to two minutes); that wait must not use up the
/// script's 60 seconds. Host calls are bounded app-side by their own limits instead.
/// </summary>
/// <remarks>Checked by Jint between statements, like its other constraints.</remarks>
internal sealed class ScriptClock : Constraint
{
    private readonly TimeProvider _time;
    private readonly TimeSpan _limit;
    private long _started;
    private long? _pausedAt;
    private TimeSpan _excluded;

    public ScriptClock(TimeProvider time, TimeSpan limit)
    {
        _time = time;
        _limit = limit;
        _started = time.GetTimestamp();
    }

    /// <summary>Script time so far: elapsed time minus time spent in host calls.</summary>
    public TimeSpan ScriptTime
    {
        get
        {
            var now = _time.GetTimestamp();
            var paused = _pausedAt is { } p ? _time.GetElapsedTime(p, now) : TimeSpan.Zero;
            return _time.GetElapsedTime(_started, now) - _excluded - paused;
        }
    }

    /// <summary>A host call starts; its wait does not count.</summary>
    public void Pause() => _pausedAt ??= _time.GetTimestamp();

    /// <summary>The host call returned.</summary>
    public void Resume()
    {
        if (_pausedAt is { } p)
        {
            _excluded += _time.GetElapsedTime(p);
            _pausedAt = null;
        }
    }

    public override void Check()
    {
        if (_pausedAt is null && ScriptTime > _limit)
        {
            throw new TimeoutException();
        }
    }

    public override void Reset()
    {
        _started = _time.GetTimestamp();
        _pausedAt = null;
        _excluded = TimeSpan.Zero;
    }
}
