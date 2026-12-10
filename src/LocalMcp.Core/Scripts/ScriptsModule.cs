using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Scripts;

/// <summary>Registers the saved-script library (WP 3A-1).</summary>
internal sealed class ScriptsModule : IServiceModule
{
    public void Register(IServiceCollection services) =>
        services.TryAddSingleton<IScriptLibrary, JsonScriptLibrary>();
}
