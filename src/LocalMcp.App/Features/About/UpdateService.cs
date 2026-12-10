using LocalMcp.App.Localization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalMcp.App.Features.About;

/// <summary>Where the updater stands.</summary>
internal enum UpdateStatus
{
    /// <summary>Not running from an installation (development build): updates are off.</summary>
    NotInstalled,

    /// <summary>Installed; no check has finished yet.</summary>
    Idle,

    Checking,

    UpToDate,

    Downloading,

    /// <summary>An update is downloaded and is installed when the user restarts the app from the About page.</summary>
    ReadyToRestart,

    /// <summary>The last check or download failed; <see cref="UpdateState.Error"/> says why.</summary>
    Failed,
}

/// <summary>A snapshot of the updater for the About page.</summary>
/// <param name="Status">Where the updater stands.</param>
/// <param name="NewVersion">The version found or downloaded, if any.</param>
/// <param name="Error">Why the last check failed (<see cref="UpdateStatus.Failed"/>).</param>
/// <param name="LastChecked">When the last check finished, successfully or not.</param>
internal sealed record UpdateState(UpdateStatus Status, string? NewVersion = null, string? Error = null, DateTimeOffset? LastChecked = null);

/// <summary>
/// Checks the release feed shortly after start-up and then once a day, and downloads a newer
/// version when there is one. It never installs: the user does that with "Restart to update"
/// (<see cref="AboutViewModel"/>). Errors become <see cref="UpdateStatus.Failed"/>, never
/// exceptions. Does nothing when the app is not installed.
/// </summary>
internal sealed partial class UpdateService : BackgroundService
{
    /// <summary>Wait after start-up before the first check, so it does not compete with starting the app.</summary>
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(30);

    /// <summary>Time between automatic checks.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly IUpdateClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private UpdateState? _state;

    public UpdateService(IUpdateClient client, TimeProvider time, ILogger<UpdateService> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _client = client;
        _time = time;
        _logger = logger;
    }

    /// <summary>Raised after <see cref="State"/> changes, on whatever thread changed it.</summary>
    public event EventHandler? StateChanged;

    /// <summary>The current state. The first read finds out whether the app is installed.</summary>
    public UpdateState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state ??= InitialState();
            }
        }
    }

    /// <summary>The installed version, or null for a development build.</summary>
    public string? InstalledVersion => _client.IsInstalled ? _client.InstalledVersion : null;

    /// <summary>
    /// Checks for an update now and downloads it if there is one. Returns at once when the app is
    /// not installed or a check is already running. Never throws except for cancellation.
    /// </summary>
    public async Task CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (State.Status == UpdateStatus.NotInstalled)
        {
            return;
        }

        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return; // a check is already running; its result will be shown
        }

        var previous = State;
        try
        {
            SetState(previous with { Status = UpdateStatus.Checking, Error = null });
            var update = await _client.CheckAsync(cancellationToken).ConfigureAwait(false);
            if (update is null)
            {
                SetState(new UpdateState(UpdateStatus.UpToDate, LastChecked: _time.GetUtcNow()));
                return;
            }

            if (_client.PendingVersion is { } pending && string.Equals(pending, update.Version, StringComparison.OrdinalIgnoreCase))
            {
                SetState(new UpdateState(UpdateStatus.ReadyToRestart, pending, LastChecked: _time.GetUtcNow()));
                return;
            }

            SetState(new UpdateState(UpdateStatus.Downloading, update.Version, LastChecked: _time.GetUtcNow()));
            await _client.DownloadAsync(update, cancellationToken).ConfigureAwait(false);
            LogDownloaded(_logger, update.Version);
            SetState(new UpdateState(UpdateStatus.ReadyToRestart, update.Version, LastChecked: _time.GetUtcNow()));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState(previous);
            throw;
        }
#pragma warning disable CA1031 // Network, feed and disk errors of any kind are shown on the About page, not thrown.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCheckFailed(_logger, ex);

            // An update downloaded earlier can still be installed.
            var pending = previous.Status == UpdateStatus.ReadyToRestart ? previous.NewVersion : null;
            SetState(new UpdateState(pending is null ? UpdateStatus.Failed : UpdateStatus.ReadyToRestart, pending, T.Format("About.CheckFailed", Describe(ex)), _time.GetUtcNow()));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Starts the updater for the downloaded update; the caller then exits the app. Returns an
    /// error message instead of throwing; null on success.
    /// </summary>
    public string? PrepareRestart()
    {
        if (State.Status != UpdateStatus.ReadyToRestart)
        {
            return T.Get("About.NoUpdateReady");
        }

        try
        {
            _client.ApplyAfterExit();
            return null;
        }
#pragma warning disable CA1031 // Shown to the user; the app keeps running on the current version.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogApplyFailed(_logger, ex);
            var message = T.Format("About.ApplyFailed", Describe(ex));
            SetState(State with { Status = UpdateStatus.Failed, Error = message });
            return message;
        }
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off the start-up path: finding the installation reads files.
        await Task.Yield();
        if (State.Status == UpdateStatus.NotInstalled)
        {
            return;
        }

        try
        {
            await Task.Delay(FirstCheckDelay, _time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckNowAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(CheckInterval, _time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The app is exiting.
        }
    }

    private UpdateState InitialState()
    {
        try
        {
            if (!_client.IsInstalled)
            {
                return new UpdateState(UpdateStatus.NotInstalled);
            }

            return _client.PendingVersion is { } pending
                ? new UpdateState(UpdateStatus.ReadyToRestart, pending)
                : new UpdateState(UpdateStatus.Idle);
        }
#pragma warning disable CA1031 // A broken installation means no updates, not a broken app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCheckFailed(_logger, ex);
            return new UpdateState(UpdateStatus.NotInstalled);
        }
    }

    private void SetState(UpdateState state)
    {
        lock (_stateLock)
        {
            _state = state;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string Describe(Exception ex)
    {
        var message = ex.GetBaseException().Message;
        return string.IsNullOrWhiteSpace(message) ? ex.GetType().Name : message;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Update {Version} downloaded; it is installed when the user restarts the app.")]
    private static partial void LogDownloaded(ILogger logger, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Update check failed.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not start the updater.")]
    private static partial void LogApplyFailed(ILogger logger, Exception exception);
}
