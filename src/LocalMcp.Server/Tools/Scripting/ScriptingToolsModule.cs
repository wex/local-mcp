using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Tools.Scripting;

/// <summary>
/// Registers what <c>run_js</c> needs besides <see cref="IScriptRunner"/> (the worker-based
/// runner from LocalMcp.Scripting in the app; a fake in tests).
/// </summary>
internal sealed class ScriptingToolsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(ScriptLimits.Default);
        services.TryAddSingleton<ScriptRunService>();
    }
}
