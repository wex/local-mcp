using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Workspace.Loading;

/// <summary>Registers the workspace loader (WP 2C).</summary>
internal sealed class WorkspaceLoaderModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddSingleton<IWorkspaceLoader, WorkspaceLoader>();
}
