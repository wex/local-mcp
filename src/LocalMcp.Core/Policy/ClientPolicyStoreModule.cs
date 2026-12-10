using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Policy;

/// <summary>Registers the remote clients' policy store (WP 5B).</summary>
internal sealed class ClientPolicyStoreModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<JsonClientPolicyStore>();
        services.TryAddSingleton<IClientPolicyStore>(sp => sp.GetRequiredService<JsonClientPolicyStore>());
    }
}
