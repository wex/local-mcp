using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Apis;

/// <summary>Registers the API source store, the API client and the API workspace loader (WP 9A).</summary>
internal sealed class ApisModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IApiSourceStore, JsonApiSourceStore>();
        services.TryAddSingleton<IApiClient, ApiClient>();
        services.TryAddSingleton<IApiWorkspaceLoader, ApiWorkspaceLoader>();
    }
}
