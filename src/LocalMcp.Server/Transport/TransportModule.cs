using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LocalMcp.Server.Transport;

/// <summary>Registers the pipe listener (a hosted service) and the per-connection session plumbing.</summary>
internal sealed class TransportModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(new PipeServerOptions());
        services.TryAddSingleton<SessionRegistry>();
        services.TryAddScoped<ClientSession>();
        services.TryAddSingleton<McpSessionRunner>();
        services.TryAddSingleton<PipeListener>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PipeListener>(sp => sp.GetRequiredService<PipeListener>()));
    }
}
