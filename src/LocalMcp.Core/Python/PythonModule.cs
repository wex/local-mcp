using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Tunnels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LocalMcp.Core.Python;

/// <summary>
/// Registers the Python settings store and the uv downloader (WP 10A). The runtime itself is in
/// LocalMcp.Scripting, which holds the job object and the Medium-integrity launch.
/// </summary>
internal sealed class PythonModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IPythonSettings>(sp => new JsonPythonSettings(sp.GetRequiredService<AppPaths>()));
        services.TryAddSingleton<IAuthenticodeVerifier>(_ => new WinTrustVerifier(checkRevocation: true));
        services.TryAddSingleton<IUvDownloader>(sp => new UvDownloader(PythonHttp.Client, sp.GetRequiredService<IAuthenticodeVerifier>()));
    }
}
