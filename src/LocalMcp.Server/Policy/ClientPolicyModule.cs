using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Policy;

/// <summary>Registers the remote clients' policy and its tool-list filter (WP 5B). The store comes from Core.</summary>
internal sealed class ClientPolicyModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<ClientPolicies>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IToolVisibility, ClientPolicyToolVisibility>());
    }
}
