using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Tools;

/// <summary>Registers tool discovery and the executor every tool runs through.</summary>
internal sealed class ToolsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<ToolCatalog>();
        services.TryAddSingleton<ToolExecutor>();
    }
}
