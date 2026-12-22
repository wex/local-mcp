using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Runtime;

/// <summary>Registers the runtime services every component may depend on.</summary>
internal sealed class RuntimeModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(_ => AppPaths.Resolve());
        services.TryAddSingleton<IProjectStore, ProjectStore>();
        services.TryAddSingleton<IPauseState, PauseState>();
    }
}
