using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Packages;

/// <summary>Registers project packages (WP 6B), used by the app's Sharing page.</summary>
internal sealed class PackagesModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(new ProjectPackageLimits());
        services.TryAddSingleton<ProjectPackageService>();
        services.TryAddSingleton<IProjectPackageService>(sp => sp.GetRequiredService<ProjectPackageService>());
    }
}
