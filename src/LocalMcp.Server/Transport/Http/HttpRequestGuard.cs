using System.Globalization;
using System.Net;
using System.Security.Claims;
using LocalMcp.Core.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace LocalMcp.Server.Transport.Http;

/// <summary>
/// The checks every HTTP request passes before it reaches the MCP endpoint (SPEC 4.1):
/// a loopback peer, a <c>Host</c> that names a loopback address and the listening port, no
/// <c>Origin</c> or a loopback one (both against DNS rebinding), no tunnel or forwarding
/// header (decision 0001, 4.3: tunnel traffic belongs on the remote listener), and a valid
/// local client token in <c>Authorization: Bearer</c>. Refusals carry no body and no detail:
/// 403 for the first four, 401 with <c>WWW-Authenticate: Bearer</c> for the token.
/// </summary>
internal static class HttpRequestGuard
{
    /// <summary>Authentication type of the principal of an accepted request.</summary>
    public const string AuthenticationType = "local-mcp-client-token";

    private const string BearerPrefix = "Bearer ";

    private static readonly string[] LoopbackHosts = ["127.0.0.1", "[::1]", "localhost"];

    /// <summary>Headers a reverse proxy or tunnel adds; a request with any of them did not come from this computer's own client.</summary>
    private static readonly string[] ForwardingHeaders =
    [
        "Forwarded",
        "X-Real-IP",
        "True-Client-IP",
        "CF-Connecting-IP",
        "CF-Ray",
        "Tailscale-Funnel-Request",
    ];

    /// <summary>Header name prefixes of the same kind (<c>X-Forwarded-For</c>, <c>X-Tunnel-Authorization</c>, <c>ngrok-skip-browser-warning</c>...).</summary>
    private static readonly string[] ForwardingHeaderPrefixes = ["X-Forwarded-", "X-Tunnel-", "ngrok-"];

    public enum Verdict
    {
        Allowed,
        Forbidden,
        Unauthorized,
    }

    /// <summary>Whether <paramref name="host"/> is <c>127.0.0.1:port</c>, <c>[::1]:port</c> or <c>localhost:port</c>.</summary>
    public static bool IsAllowedHost(HostString host, int port)
    {
        if (!host.HasValue || host.Port != port)
        {
            return false;
        }

        // HostString.Host keeps the brackets of an IPv6 literal.
        var name = host.Host;
        return LoopbackHosts.Any(h => string.Equals(h, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether the <c>Origin</c> header is acceptable: absent (non-browser clients), or an
    /// <c>http</c>/<c>https</c> origin on a loopback host. A page on the internet, a page whose
    /// host name merely resolves to 127.0.0.1 (DNS rebinding) and the opaque origin
    /// <c>null</c> are all refused.
    /// </summary>
    public static bool IsAllowedOrigin(string? origin)
    {
        if (origin is null)
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.PathAndQuery != "/" || uri.UserInfo.Length > 0)
        {
            return false;
        }

        // IdnHost has no brackets around an IPv6 literal.
        return string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(uri.IdnHost, out var address) && IPAddress.IsLoopback(address));
    }

    /// <summary>The token of an <c>Authorization: Bearer &lt;token&gt;</c> header, or null.</summary>
    public static string? ReadBearer(string? authorization)
    {
        if (authorization is null
            || authorization.Length <= BearerPrefix.Length
            || !authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = authorization[BearerPrefix.Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    /// <summary>
    /// Whether the request carries a header that a reverse proxy or tunnel adds
    /// (<c>X-Forwarded-*</c>, <c>Forwarded</c>, <c>CF-Connecting-IP</c>, <c>X-Tunnel-*</c>,
    /// <c>Tailscale-Funnel-Request</c>, <c>ngrok-*</c> and a few more).
    /// </summary>
    public static bool HasForwardingHeader(IHeaderDictionary headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        foreach (var name in headers.Keys)
        {
            if (ForwardingHeaders.Any(h => string.Equals(h, name, StringComparison.OrdinalIgnoreCase))
                || ForwardingHeaderPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The checks that need no token store: peer, Host, Origin and no forwarding headers.</summary>
    public static Verdict CheckOrigin(HttpContext context, int port)
    {
        ArgumentNullException.ThrowIfNull(context);
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && !IPAddress.IsLoopback(remote))
        {
            return Verdict.Forbidden;
        }

        var headers = context.Request.Headers;
        if (headers.Host.Count != 1 || !IsAllowedHost(context.Request.Host, port))
        {
            return Verdict.Forbidden;
        }

        var origins = headers.Origin;
        if (origins.Count > 1 || !IsAllowedOrigin(origins.Count == 0 ? null : origins[0]))
        {
            return Verdict.Forbidden;
        }

        if (HasForwardingHeader(headers))
        {
            return Verdict.Forbidden;
        }

        return Verdict.Allowed;
    }

    /// <summary>The principal of a request authenticated by <paramref name="token"/>: its id is what the MCP SDK binds a session to.</summary>
    public static ClaimsPrincipal Principal(ClientToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, token.Id.ToString("D", CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, token.Label),
            ],
            AuthenticationType);
        return new ClaimsPrincipal(identity);
    }

    /// <summary>The token label of an authenticated principal, or null.</summary>
    public static string? Label(ClaimsPrincipal? user) =>
        user?.Identity is { IsAuthenticated: true, AuthenticationType: AuthenticationType } ? user.FindFirstValue(ClaimTypes.Name) : null;

    /// <summary>The token id of an authenticated principal, or null.</summary>
    public static Guid? TokenId(ClaimsPrincipal? user) =>
        user?.Identity is { IsAuthenticated: true, AuthenticationType: AuthenticationType }
        && Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? id
            : null;

    public static Task RefuseAsync(HttpContext context, Verdict verdict)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.Response;
        response.Headers.Clear();
        if (verdict == Verdict.Unauthorized)
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
        }
        else
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
        }

        response.ContentLength = 0;
        return Task.CompletedTask;
    }
}
