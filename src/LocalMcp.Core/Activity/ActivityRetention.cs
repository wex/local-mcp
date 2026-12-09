using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Activity;

/// <summary>
/// Deletes activity entries older than the retention period (SPEC 7.3: 30 days by default).
/// Core has no background scheduler: the app calls <see cref="RunAsync"/> at start-up and
/// then every <see cref="RecommendedInterval"/>.
/// </summary>
public sealed class ActivityRetention
{
    private readonly IActivityLog _log;
    private readonly TimeProvider _timeProvider;
    private TimeSpan _period = DefaultPeriod;

    public ActivityRetention(IActivityLog log, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _log = log;
        _timeProvider = timeProvider;
    }

    public static TimeSpan DefaultPeriod { get; } = TimeSpan.FromDays(30);

    /// <summary>How often the app should call <see cref="RunAsync"/> while it runs.</summary>
    public static TimeSpan RecommendedInterval { get; } = TimeSpan.FromDays(1);

    /// <summary>How long entries are kept. Must be positive.</summary>
    public TimeSpan Period
    {
        get => _period;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _period = value;
        }
    }

    /// <summary>The instant before which entries are deleted if <see cref="RunAsync"/> runs now.</summary>
    public DateTimeOffset Cutoff => _timeProvider.GetUtcNow() - _period;

    /// <summary>Deletes entries older than <see cref="Period"/>. Returns how many were deleted.</summary>
    public Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        _log.PruneAsync(Cutoff, cancellationToken);
}
