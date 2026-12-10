using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>Registers the built-in authorization server as the remote listener's auth extension (WP 5C).</summary>
internal sealed class OAuthServerModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<OAuthServerOptions>();
        services.TryAddSingleton<IClientMetadataSource, ClientMetadataFetcher>();
        services.TryAddSingleton<OAuthAuthorizationServer>();
        services.TryAddSingleton<IRemoteAuthExtension>(sp => sp.GetRequiredService<OAuthAuthorizationServer>());
    }
}
