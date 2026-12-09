using LocalMcp.Core.Activity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Maintenance;

/// <summary>
/// Prunes the activity log (SPEC 7.3): once at start-up, then every
/// <see cref="ActivityRetention.RecommendedInterval"/>. Failures are logged and retried at the
/// next interval; they never stop the app.
/// </summary>
internal sealed partial class ActivityRetentionService : BackgroundService
{
    private readonly ActivityRetention _retention;
    private readonly TimeProvider _time;
    private readonly ILogger<ActivityRetentionService> _logger;

    public ActivityRetentionService(ActivityRetention retention, TimeProvider time, ILogger<ActivityRetentionService> logger)
    {
        _retention = retention;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ActivityRetention.RecommendedInterval, _time);
        do
        {
            try
            {
                var removed = await _retention.RunAsync(stoppingToken).ConfigureAwait(false);
                LogPruned(removed, _retention.Cutoff);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Retention is housekeeping: log and try again next time.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Activity log retention removed {Removed} entries older than {Cutoff}.")]
    private partial void LogPruned(int removed, DateTimeOffset cutoff);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Activity log retention failed; it is retried at the next interval.")]
    private partial void LogFailed(Exception exception);
}
