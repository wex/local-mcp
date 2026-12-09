using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Scripting.Engine;

/// <summary>
/// Registers <see cref="ScriptEngine"/> (stateless, so a singleton) for the script worker.
/// <see cref="InProcessScriptRunner"/> is intentionally not registered.
/// </summary>
internal sealed class ScriptEngineModule : IServiceModule
{
    public void Register(IServiceCollection services) => services.TryAddSingleton<ScriptEngine>();
}
