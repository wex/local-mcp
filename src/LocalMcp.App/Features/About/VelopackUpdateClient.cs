using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;

namespace LocalMcp.App.Features.About;

/// <summary>
/// <see cref="IUpdateClient"/> over Velopack, reading the public GitHub releases of the
/// repository (no token: the releases are public). See docs/release.md.
/// </summary>
internal sealed partial class VelopackUpdateClient : IUpdateClient
{
    /// <summary>Where releases are published (.github/workflows/release.yml).</summary>
    public const string RepositoryUrl = "https://github.com/wex/local-mcp";

    private readonly Lazy<UpdateManager?> _manager;
    private readonly ILogger<VelopackUpdateClient> _logger;

    public VelopackUpdateClient(ILogger<VelopackUpdateClient> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _manager = new Lazy<UpdateManager?>(Create, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public bool IsInstalled => _manager.Value is not null;

    public string? InstalledVersion => _manager.Value?.CurrentVersion?.ToString();

    public string? PendingVersion => _manager.Value?.UpdatePendingRestart?.Version?.ToString();

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken)
    {
        var manager = Manager();
        cancellationToken.ThrowIfCancellationRequested();
        var info = await manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        return info is null ? null : new AvailableUpdate(info.TargetFullRelease.Version.ToString(), info);
    }

    public Task DownloadAsync(AvailableUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Handle is not UpdateInfo info)
        {
            throw new ArgumentException("The update was not found by this client.", nameof(update));
        }

        return Manager().DownloadUpdatesAsync(info, progress: null, cancelToken: cancellationToken);
    }

    public void ApplyAfterExit()
    {
        var manager = Manager();
        var pending = manager.UpdatePendingRestart
            ?? throw new InvalidOperationException("No downloaded update is waiting to be installed.");
        manager.WaitExitThenApplyUpdates(pending, silent: false, restart: true, restartArgs: []);
    }

    private UpdateManager Manager() =>
        _manager.Value ?? throw new InvalidOperationException("local-mcp is not running from an installation, so it cannot update itself.");

    private UpdateManager? Create()
    {
        try
        {
            var manager = new UpdateManager(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false));
            if (manager.IsInstalled)
            {
                return manager;
            }

            LogNotInstalled(_logger);
            return null;
        }
#pragma warning disable CA1031 // Any failure to find the installation means "not installed": updates are skipped, the app runs on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogLocatorFailed(_logger, ex);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Not running from a Velopack installation; updates are off.")]
    private static partial void LogNotInstalled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not locate the Velopack installation; updates are off.")]
    private static partial void LogLocatorFailed(ILogger logger, Exception exception);
}
