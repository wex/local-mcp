using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Clients;

/// <summary>Registers the HTTP transport settings and the client token store (WP 4A), and the remote access settings (WP 5A).</summary>
internal sealed class ClientsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IHttpTransportSettings, JsonHttpTransportSettings>();
        services.TryAddSingleton<IClientTokenStore, DpapiClientTokenStore>();
        services.TryAddSingleton<IPairingWindow, PairingWindow>();
        services.TryAddSingleton<IRemoteAccessSettings, JsonRemoteAccessSettings>();
    }
}
