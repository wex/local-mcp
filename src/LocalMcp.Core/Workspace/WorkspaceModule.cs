using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Workspace;

/// <summary>Registers the workspace engine (WP 2A) and the user's workspace settings.</summary>
internal sealed class WorkspaceModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        // Workspace options come from the settings store; read IWorkspaceSettings.Current when
        // they are needed instead of injecting a WorkspaceOptions snapshot.
        services.TryAddSingleton(_ => WorkspaceSettingsRules.ForThisMachine());
        services.TryAddSingleton<JsonWorkspaceSettings>();
        services.TryAddSingleton<IWorkspaceSettings>(sp => sp.GetRequiredService<JsonWorkspaceSettings>());

        services.TryAddSingleton<WorkspaceManager>();
        services.TryAddSingleton<IWorkspaceManager>(sp => sp.GetRequiredService<WorkspaceManager>());

        // Same instance: the server tells every observer when a session ends, and the manager
        // then deletes that session's workspace.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISessionObserver, WorkspaceManager>(sp => sp.GetRequiredService<WorkspaceManager>()));
    }
}
