using LocalMcp.App.Localization;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;

namespace LocalMcp.App.Features.About;

/// <summary>
/// <see cref="IUpdateClient"/> over Velopack, reading the public GitHub releases of the
/// repository (no token: the releases are public). See docs/release.md.
/// <para>
/// In a portable copy (PLAN 7j) it reports "not installed" without creating Velopack's manager:
/// <c>Update.exe</c> is in a portable folder, so the manager would say the copy can update.
/// <see cref="UpdateService"/> already never calls it there; this is the second lock on the door.
/// </para>
/// </summary>
internal sealed partial class VelopackUpdateClient : IUpdateClient
{
    /// <summary>Where releases are published (.github/workflows/release.yml).</summary>
    public const string RepositoryUrl = "https://github.com/wex/local-mcp";

    private readonly Lazy<UpdateManager?> _manager;
    private readonly ILogger<VelopackUpdateClient> _logger;

    /// <param name="logger">The app log.</param>
    /// <param name="paths">Says whether this is a portable copy; without it the copy counts as not portable.</param>
    public VelopackUpdateClient(ILogger<VelopackUpdateClient> logger, AppPaths? paths = null)
        : this(logger, paths, CreateManager)
    {
    }

    /// <summary>For tests: <paramref name="createManager"/> stands in for Velopack.</summary>
    internal VelopackUpdateClient(ILogger<VelopackUpdateClient> logger, AppPaths? paths, Func<UpdateManager> createManager)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(createManager);
        _logger = logger;
        var portable = paths?.IsPortable == true;
        _manager = new Lazy<UpdateManager?>(() => portable ? Portable() : Create(createManager), LazyThreadSafetyMode.ExecutionAndPublication);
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
            ?? throw new InvalidOperationException(T.Get("About.NoPendingUpdate"));
        manager.WaitExitThenApplyUpdates(pending, silent: false, restart: true, restartArgs: []);
    }

    private UpdateManager Manager() =>
        _manager.Value ?? throw new InvalidOperationException(T.Get("About.NotAnInstallation"));

    private static UpdateManager CreateManager() =>
        new(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false));

    private UpdateManager? Portable()
    {
        LogPortable(_logger);
        return null;
    }

    private UpdateManager? Create(Func<UpdateManager> createManager)
    {
        try
        {
            var manager = createManager();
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

    [LoggerMessage(Level = LogLevel.Information, Message = "A portable copy does not update itself; Velopack is not used.")]
    private static partial void LogPortable(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Not running from a Velopack installation; updates are off.")]
    private static partial void LogNotInstalled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not locate the Velopack installation; updates are off.")]
    private static partial void LogLocatorFailed(ILogger logger, Exception exception);
}
