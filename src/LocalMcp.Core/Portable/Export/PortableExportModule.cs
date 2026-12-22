using LocalMcp.Core.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Portable.Export;

/// <summary>Registers the portable copy exporter (WP 12E), used by the app's Sharing page.</summary>
internal sealed class PortableExportModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IPortableProgramSource, RunningProgramSource>();
        services.TryAddSingleton<IPortableCopyExporter, PortableCopyExporter>();
    }
}
