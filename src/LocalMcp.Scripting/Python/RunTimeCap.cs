namespace LocalMcp.Scripting.Python;

/// <summary>
/// The time cap of a job (PLAN 7i). A Python run's cap counts wall-clock time since the start
/// minus the time the run spent waiting for the user's approval (<see cref="Core.Contracts.IScriptHost.ApprovalWait"/>,
/// read at every check, so a wait in progress is left out too). Because that time can grow at
/// any moment, the cap is not a fixed timer: <see cref="WaitAsync"/> sleeps until the cap could
/// first be reached, then checks again with the current waits. A ceiling of wall-clock time
/// (<see cref="Cap"/> plus <see cref="CeilingMargin"/>) ends the run whatever it waited for.
/// </summary>
internal sealed class RunTimeCap
{
    /// <summary>How much longer than its cap a run may take in wall-clock time, waits included.</summary>
    public static readonly TimeSpan CeilingMargin = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The shortest sleep between checks: while a wait is in progress the counted time stands
    /// still, so a cap almost reached would otherwise be checked again and again.
    /// </summary>
    internal static readonly TimeSpan MinimumRecheck = TimeSpan.FromMilliseconds(50);

    private readonly Func<TimeSpan> _uncounted;

    /// <param name="cap">The time the job may count.</param>
    /// <param name="uncounted">The wall-clock time since the start that does not count (approval waits); read at every check.</param>
    /// <param name="ceiling">Wall-clock time after which the job ends whatever <paramref name="uncounted"/> says.</param>
    public RunTimeCap(TimeSpan cap, Func<TimeSpan> uncounted, TimeSpan ceiling)
    {
        ArgumentNullException.ThrowIfNull(uncounted);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cap, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, cap);
        Cap = cap;
        Ceiling = ceiling;
        _uncounted = uncounted;
    }

    /// <summary>A plain wall-clock cap (uv's own commands).</summary>
    public static RunTimeCap Fixed(TimeSpan cap) => new(cap, static () => TimeSpan.Zero, cap);

    /// <summary>A run's cap: <paramref name="cap"/> without <paramref name="approvalWait"/>, and the ceiling of <see cref="CeilingMargin"/> more.</summary>
    public static RunTimeCap WithoutApprovalWaits(TimeSpan cap, Func<TimeSpan> approvalWait) => new(cap, approvalWait, cap + CeilingMargin);

    public TimeSpan Cap { get; }

    public TimeSpan Ceiling { get; }

    /// <summary>Where the job stands after <paramref name="elapsed"/> of wall-clock time.</summary>
    public RunTimeCheck Check(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        // The host measures waits with its own clock: never more than the time that passed.
        var waited = _uncounted();
        waited = waited < TimeSpan.Zero ? TimeSpan.Zero : waited > elapsed ? elapsed : waited;
        var counted = elapsed - waited;
        var leftOfCap = Cap - counted;
        var leftOfCeiling = Ceiling - elapsed;
        return new RunTimeCheck(
            leftOfCap < leftOfCeiling ? leftOfCap : leftOfCeiling,
            counted,
            waited,
            elapsed,
            CeilingReached: leftOfCeiling <= TimeSpan.Zero && leftOfCap > TimeSpan.Zero);
    }

    /// <summary>
    /// Waits for <paramref name="exited"/>, checking the cap whenever it could have been reached.
    /// Returns null when the job ended first, or the check that found the cap (or the ceiling)
    /// reached. Cancellation throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="started">The start, a <paramref name="time"/> timestamp.</param>
    public async Task<RunTimeCheck?> WaitAsync(Task exited, TimeProvider time, long started, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exited);
        ArgumentNullException.ThrowIfNull(time);
        while (true)
        {
            if (exited.IsCompleted)
            {
                return null;
            }

            var check = Check(time.GetElapsedTime(started));
            if (check.Expired)
            {
                return check;
            }

            var sleep = check.Remaining < MinimumRecheck ? MinimumRecheck : check.Remaining;
            try
            {
                await exited.WaitAsync(sleep, time, cancellationToken).ConfigureAwait(false);
                return null;
            }
            catch (TimeoutException)
            {
                // Check again: waits for approval may have moved the cap.
            }
        }
    }
}

/// <summary>Where a job stands against its <see cref="RunTimeCap"/>.</summary>
/// <param name="Remaining">Time until the cap or the ceiling could be reached; zero or less when one is.</param>
/// <param name="Counted">The time that counts (wall-clock time minus waits).</param>
/// <param name="Uncounted">The time spent waiting for approval, left out.</param>
/// <param name="Elapsed">Wall-clock time since the start.</param>
/// <param name="CeilingReached">True when the ceiling ended the job rather than the cap.</param>
internal readonly record struct RunTimeCheck(TimeSpan Remaining, TimeSpan Counted, TimeSpan Uncounted, TimeSpan Elapsed, bool CeilingReached)
{
    public bool Expired => Remaining <= TimeSpan.Zero;
}
