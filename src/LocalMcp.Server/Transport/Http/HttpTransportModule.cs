using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.Server.Transport.Http;

/// <summary>Registers the HTTP transport (a hosted service, off until the user turns it on) and its status (WP 4A).</summary>
internal sealed class HttpTransportModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<SessionRegistry>();
        services.TryAddScoped<ClientSession>();
        services.TryAddSingleton<McpSessionRunner>();
        services.TryAddSingleton<HttpTransportStatus>();
        services.TryAddSingleton<HttpTransportHost>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, HttpTransportHost>(sp => sp.GetRequiredService<HttpTransportHost>()));
    }
}
