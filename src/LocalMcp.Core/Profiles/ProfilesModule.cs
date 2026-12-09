using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Profiles;

/// <summary>Registers the profile store and the DPAPI secret store (WP 1E).</summary>
internal sealed class ProfilesModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IProfileStore, JsonProfileStore>();
        services.TryAddSingleton<ISecretStore, DpapiSecretStore>();
    }
}
