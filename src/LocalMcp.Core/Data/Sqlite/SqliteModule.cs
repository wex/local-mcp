using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Data.Sqlite;

/// <summary>Registers the SQLite driver (WP 1B).</summary>
internal sealed class SqliteModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDatabaseDriver, SqliteDriver>());
}
