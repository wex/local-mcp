using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Activity;

/// <summary>Registers the activity log (WP 1F).</summary>
internal sealed class ActivityModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<SqliteActivityLog>();
        services.TryAddSingleton<IActivityLog>(sp => sp.GetRequiredService<SqliteActivityLog>());
        services.TryAddSingleton<ActivityRetention>();
    }
}
