using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>Registers the per-run pipe bridge of Python scripts (WP 10B).</summary>
internal sealed class PythonBridgeModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton(ScriptLimits.Default);
        services.TryAddSingleton<IPythonHostBridgeFactory, PythonHostBridgeFactory>();
    }
}
