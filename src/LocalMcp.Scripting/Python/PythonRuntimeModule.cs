using System.Runtime.Versioning;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.Scripting.Python;

/// <summary>
/// Registers <see cref="IPythonRuntime"/> (WP 10A). The <see cref="IPythonHostBridgeFactory"/>
/// (WP 10B) is looked up when a run starts, so the runtime's status and install work without it.
/// </summary>
internal sealed class PythonRuntimeModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IPythonRuntime>(sp => OperatingSystem.IsWindows()
            ? Create(sp)
            : throw new PlatformNotSupportedException("Python runs only on Windows."));
    }

    [SupportedOSPlatform("windows")]
    private static PythonRuntime Create(IServiceProvider sp) => new(
        sp.GetRequiredService<IPythonSettings>(),
        sp.GetRequiredService<AppPaths>(),
        sp.GetService<IUvDownloader>() ?? UvDownloader.CreateDefault(),
        () => sp.GetRequiredService<IPythonHostBridgeFactory>(),
        new JobProcessRunner(sp.GetService<TimeProvider>() ?? TimeProvider.System),
        PythonEnvironment.SystemProxy,
        sp.GetService<ILogger<PythonRuntime>>() ?? NullLogger<PythonRuntime>.Instance);
}
