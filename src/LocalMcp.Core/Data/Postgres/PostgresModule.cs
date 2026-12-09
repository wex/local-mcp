using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>Registers the PostgreSQL driver as one of the <see cref="IDatabaseDriver"/> implementations.</summary>
internal sealed class PostgresModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDatabaseDriver, PostgresDriver>());
}
