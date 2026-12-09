using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Sql;

/// <summary>Registers the SQL lexer (WP 1A).</summary>
internal sealed class SqlModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddSingleton<ISqlPreparer, SqlPreparer>();
}
