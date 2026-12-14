using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Tools.Apis;

/// <summary>
/// Registers what the API tools, the API form of <c>workspace_load</c> and scripts' <c>api.*</c>
/// share (WP 9C), and the sources as tool visibility reads them (PLAN 7i). The API source
/// store, client and loader come from Core (WP 9A).
/// </summary>
internal sealed class ApiToolsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<ApiAccess>();
        services.TryAddSingleton<ApiSourceSnapshot>();
    }
}
