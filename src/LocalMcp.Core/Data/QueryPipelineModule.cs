using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Data;

/// <summary>Registers the query pipeline (WP 1B). Drivers register themselves in their own modules.</summary>
internal sealed class QueryPipelineModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddSingleton<IQueryRunner, QueryRunner>();
}
