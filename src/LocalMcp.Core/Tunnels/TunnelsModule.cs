using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// Registers tunnel automation (WP 6A): settings, DPAPI secrets, the ngrok and Cloudflare
/// providers, the signature check, the agent launcher, setup and <see cref="ITunnelService"/>.
/// The server attaches the service to the host and supplies <see cref="IRemoteListenerState"/>.
/// </summary>
internal sealed class TunnelsModule : IServiceModule
{
    public void Register(IServiceCollection services)
    {
        services.TryAddSingleton<ITunnelSettings, JsonTunnelSettings>();
        services.TryAddSingleton<ITunnelSecrets, DpapiTunnelSecrets>();
        services.TryAddSingleton(sp => new AgentLocator(sp.GetRequiredService<AppPaths>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITunnelProvider, NgrokProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITunnelProvider, CloudflareProvider>());
        services.TryAddSingleton<IAuthenticodeVerifier>(_ => new WinTrustVerifier(checkRevocation: true));
        services.TryAddSingleton<IAgentLauncher, JobAgentLauncher>();
        services.TryAddSingleton<IVisibleCommandRunner, ConsoleCommandRunner>();
        services.TryAddSingleton(_ => new CloudflareApi(TunnelHttp.Client));
        services.TryAddSingleton(sp => new CloudflaredDownloader(TunnelHttp.Client, sp.GetRequiredService<AgentLocator>(), sp.GetRequiredService<IAuthenticodeVerifier>()));
        services.TryAddSingleton<ITunnelSetup, TunnelSetup>();
        services.TryAddSingleton<ITunnelService>(sp => new TunnelManager(
            sp.GetRequiredService<ITunnelSettings>(),
            sp.GetRequiredService<ITunnelSecrets>(),
            sp.GetRequiredService<IRemoteAccessSettings>(),
            sp.GetServices<IRemoteListenerState>(),
            sp.GetServices<ITunnelProvider>(),
            sp.GetRequiredService<IAuthenticodeVerifier>(),
            sp.GetRequiredService<IAgentLauncher>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<TunnelManager>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TunnelManager>.Instance));
    }
}

/// <summary>The HTTP client for the Cloudflare API and the cloudflared download: one per process, as HttpClient intends.</summary>
internal static class TunnelHttp
{
    private static readonly Lazy<HttpClient> Shared = new(() => new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
    })
    {
        Timeout = TimeSpan.FromMinutes(10),
    });

    public static HttpClient Client => Shared.Value;
}
