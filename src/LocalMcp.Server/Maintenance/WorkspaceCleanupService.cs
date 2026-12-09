using LocalMcp.Core.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Server.Maintenance;

/// <summary>
/// Deletes workspace files a crashed run left behind (SPEC 9.2), once at start-up, before
/// any session can create a workspace of its own.
/// </summary>
internal sealed partial class WorkspaceCleanupService : IHostedService
{
    private readonly IWorkspaceManager _workspaces;
    private readonly ILogger<WorkspaceCleanupService> _logger;

    public WorkspaceCleanupService(IWorkspaceManager workspaces, ILogger<WorkspaceCleanupService> logger)
    {
        _workspaces = workspaces;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _workspaces.CleanUpOrphansAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Clean-up is housekeeping: a failure must not stop the app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFailed(ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Removing workspaces left by an earlier run failed.")]
    private partial void LogFailed(Exception exception);
}
