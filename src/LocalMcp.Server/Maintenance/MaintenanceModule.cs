using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Server.Maintenance;

/// <summary>Registers background housekeeping.</summary>
internal sealed class MaintenanceModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        // Before the pipe listener starts taking sessions: hosted services start in order.
        services.AddHostedService<WorkspaceCleanupService>();
        services.AddHostedService<ActivityRetentionService>();
    }
}
