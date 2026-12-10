using System.Net;
using System.Reflection;

namespace LocalMcp.Core.Apis;

/// <summary>
/// The HTTP stack of API sources: one <see cref="SocketsHttpHandler"/> per process, as the
/// handler intends (connection pooling), with every automatic behaviour the guard replaces
/// turned off.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>No automatic redirects (<see cref="ApiClient"/> follows same-origin ones for reads itself)
/// and no cookies, stored or sent.</item>
/// <item>The system proxy, with the user's Windows credentials for a proxy that asks.</item>
/// <item>Certificates are checked against the system store; there is no way to ignore an error.</item>
/// <item>Pooled connections live at most two minutes, so a DNS change is picked up; each new
/// connection resolves the name again and connects to the address it got.</item>
/// <item>gzip, deflate and Brotli are decompressed; byte caps count the decompressed body.</item>
/// </list>
/// </remarks>
internal static class ApiHttp
{
    private static readonly Lazy<SocketsHttpHandler> Shared = new(CreateHandler);

    /// <summary>The process-wide handler.</summary>
    public static HttpMessageHandler SharedHandler => Shared.Value;

    /// <summary><c>local-mcp/&lt;version&gt;</c>.</summary>
    public static string UserAgent { get; } = "local-mcp/" + Version();

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = true,
        DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    };

    private static string Version()
    {
        var informational = typeof(ApiHttp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = string.IsNullOrWhiteSpace(informational)
            ? typeof(ApiHttp).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
            : informational.Split('+')[0];
        return version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? version : "0.0.0";
    }
}
