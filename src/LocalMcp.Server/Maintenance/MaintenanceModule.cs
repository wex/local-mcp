using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Server.Maintenance;

/// <summary>Registers background housekeeping.</summary>
internal sealed class MaintenanceModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.AddHostedService<ActivityRetentionService>();
}
