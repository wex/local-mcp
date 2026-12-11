using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Server.Tools.Python;

/// <summary>
/// Registers what <c>run_python</c> and saved Python scripts need on the server side (WP 10D).
/// The runtime and its settings come from LocalMcp.Scripting and Core, the bridge from
/// <c>Bridge/</c>.
/// </summary>
internal sealed class PythonToolsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<PythonAvailability>();
        services.TryAddSingleton<PythonRunService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IToolVisibility, PythonToolVisibility>());
    }
}
