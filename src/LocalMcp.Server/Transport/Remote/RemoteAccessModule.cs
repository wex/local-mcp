using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>Registers the remote listener (a hosted service, off until the user turns it on) and its status (WP 5A).</summary>
internal sealed class RemoteAccessModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<SessionRegistry>();
        services.TryAddScoped<ClientSession>();
        services.TryAddSingleton<McpSessionRunner>();
        services.TryAddSingleton<RemoteAccessStatus>();
        services.TryAddSingleton<RemoteAccessHost>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RemoteAccessHost>(sp => sp.GetRequiredService<RemoteAccessHost>()));
    }
}
