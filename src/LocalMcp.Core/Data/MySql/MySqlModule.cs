using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Data.MySql;

/// <summary>Registers the MySQL/MariaDB driver (WP 1D).</summary>
internal sealed class MySqlModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDatabaseDriver, MySqlDriver>());
}
