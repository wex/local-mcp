using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Workspace;

/// <summary>Registers the workspace engine (WP 2A).</summary>
internal sealed class WorkspaceModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(new WorkspaceOptions());
        services.TryAddSingleton<WorkspaceManager>();
        services.TryAddSingleton<IWorkspaceManager>(sp => sp.GetRequiredService<WorkspaceManager>());

        // Same instance: the server tells every observer when a session ends, and the manager
        // then deletes that session's workspace.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISessionObserver, WorkspaceManager>(sp => sp.GetRequiredService<WorkspaceManager>()));
    }
}
