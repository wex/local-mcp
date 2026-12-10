using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Clients.OAuth;

/// <summary>Registers the OAuth grant store and exposes it as the Clients page's <see cref="IOAuthClientStore"/> (WP 5C).</summary>
internal sealed class OAuthStoreModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<OAuthGrantStore>();
        services.TryAddSingleton<IOAuthClientStore>(sp => sp.GetRequiredService<OAuthGrantStore>());
    }
}
