using System.Globalization;
using System.Net;
using System.Security.Claims;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Transport.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>
/// The request checks of the remote listener (decision 0001, 4.3 and 4.4), for one set of
/// <see cref="RemoteAccessOptions"/>: the peer is the local tunnel agent (loopback); <c>Host</c>
/// is the public host (with or without its default port) or a configured rewrite; <c>Origin</c>
/// is absent or the public origin; the credential is in <c>Authorization: Bearer</c> or
/// <c>X-Api-Key</c>, never in the query string.
/// </summary>
internal sealed class RemoteRequestGuard
{
    /// <summary>Authentication type of the principal of an accepted request.</summary>
    public const string AuthenticationType = "local-mcp-remote";

    /// <summary>Path of the RFC 9728 protected resource metadata for the MCP endpoint.</summary>
    public const string ResourceMetadataPath = "/.well-known/oauth-protected-resource" + HttpTransportOptions.EndpointPath;

    /// <summary>The root variant of <see cref="ResourceMetadataPath"/>.</summary>
    public const string RootResourceMetadataPath = "/.well-known/oauth-protected-resource";

    public const string ApiKeyHeader = "X-Api-Key";

    private const string SourceClaim = "local-mcp/remote-source";

    private readonly (string Host, int? Port)[] _hosts;

    public RemoteRequestGuard(RemoteAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PublicBaseUrl is null || !Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var url))
        {
            throw new ArgumentException("Remote access needs a public URL.", nameof(options));
        }

        PublicBaseUrl = new Uri(url.GetLeftPart(UriPartial.Authority) + "/");
        Resource = new Uri(PublicBaseUrl, HttpTransportOptions.EndpointPath);
        ResourceMetadataUrl = new Uri(PublicBaseUrl, ResourceMetadataPath);

        var hosts = new List<(string, int?)>();
        if (url.IsDefaultPort)
        {
            hosts.Add((url.IdnHost, null));
        }

        hosts.Add((url.IdnHost, url.Port));
        foreach (var entry in options.AllowedHostRewrites)
        {
            if (ParseHost(entry) is { } rewrite)
            {
                hosts.Add(rewrite);
            }
        }

        _hosts = [.. hosts];
    }

    public enum Verdict
    {
        Allowed,
        Forbidden,
        Unauthorized,
    }

    /// <summary>Where a principal's credential came from; it decides which store's revocation ends its session.</summary>
    public enum Source
    {
        /// <summary>A remote client token (<see cref="IClientTokenStore"/>).</summary>
        Token,

        /// <summary>An access token of the OAuth extension (<see cref="IOAuthClientStore"/>).</summary>
        OAuth,
    }

    /// <summary>The configured public base URL, normalised to <c>https://host[:port]/</c>.</summary>
    public Uri PublicBaseUrl { get; }

    /// <summary>The MCP endpoint's canonical URL, the OAuth <c>resource</c>: <c>https://host/mcp</c>.</summary>
    public Uri Resource { get; }

    /// <summary>Where the protected resource metadata is, on the public URL.</summary>
    public Uri ResourceMetadataUrl { get; }

    /// <summary>The checks every request passes: loopback peer (the tunnel agent) and an allowed <c>Host</c>.</summary>
    public Verdict CheckHost(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && !IPAddress.IsLoopback(remote))
        {
            return Verdict.Forbidden;
        }

        if (context.Request.Headers.Host.Count != 1 || !IsAllowedHost(context.Request.Host))
        {
            return Verdict.Forbidden;
        }

        return Verdict.Allowed;
    }

    /// <summary>The check of the MCP endpoint: no <c>Origin</c>, or the public origin.</summary>
    public Verdict CheckOrigin(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var origins = context.Request.Headers.Origin;
        if (origins.Count > 1 || !IsAllowedOrigin(origins.Count == 0 ? null : origins[0]))
        {
            return Verdict.Forbidden;
        }

        return Verdict.Allowed;
    }

    public bool IsAllowedHost(HostString host)
    {
        if (!host.HasValue)
        {
            return false;
        }

        var name = host.Host;
        var port = host.Port;
        return _hosts.Any(h => h.Port == port && string.Equals(h.Host, name, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsAllowedOrigin(string? origin)
    {
        if (origin is null)
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && uri.Scheme == PublicBaseUrl.Scheme
            && uri.PathAndQuery == "/"
            && uri.UserInfo.Length == 0
            && uri.Port == PublicBaseUrl.Port
            && string.Equals(uri.IdnHost, PublicBaseUrl.IdnHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The credential a request presents: the token of a single <c>Authorization: Bearer</c>
    /// header, otherwise a single <c>X-Api-Key</c> header. The query string is never read.
    /// </summary>
    public static (string Value, bool IsBearer)? ReadCredential(IHeaderDictionary headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var authorization = headers.Authorization;
        if (authorization.Count == 1 && HttpRequestGuard.ReadBearer(authorization[0]) is { } bearer)
        {
            return (bearer, true);
        }

        var apiKey = headers[ApiKeyHeader];
        if (apiKey.Count == 1 && apiKey[0]?.Trim() is { Length: > 0 } key)
        {
            return (key, false);
        }

        return null;
    }

    /// <summary>The principal of a request authenticated as <paramref name="principal"/>; its id is what the MCP SDK binds a session to.</summary>
    public static ClaimsPrincipal ToClaims(RemotePrincipal principal, Source source)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, principal.Id.ToString("D", CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, principal.Label),
                new Claim(SourceClaim, source.ToString()),
            ],
            AuthenticationType);
        return new ClaimsPrincipal(identity);
    }

    /// <summary>The remote principal of an authenticated request, or null.</summary>
    public static (RemotePrincipal Principal, Source Source)? FromClaims(ClaimsPrincipal? user)
    {
        if (user?.Identity is not { IsAuthenticated: true, AuthenticationType: AuthenticationType }
            || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || user.FindFirstValue(ClaimTypes.Name) is not { } label
            || !Enum.TryParse<Source>(user.FindFirstValue(SourceClaim), out var source))
        {
            return null;
        }

        return (new RemotePrincipal(id, label), source);
    }

    /// <summary>
    /// Answers a refused request with no body: 403, or 401 with <c>WWW-Authenticate: Bearer</c>
    /// (plus <c>resource_metadata</c> when <paramref name="resourceMetadata"/> is given).
    /// </summary>
    public static Task RefuseAsync(HttpContext context, Verdict verdict, Uri? resourceMetadata)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.Response;
        response.Headers.Clear();
        if (verdict == Verdict.Unauthorized)
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            response.Headers[HeaderNames.WWWAuthenticate] = resourceMetadata is null
                ? "Bearer"
                : $"Bearer resource_metadata=\"{resourceMetadata.AbsoluteUri}\"";
        }
        else
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
        }

        response.ContentLength = 0;
        return Task.CompletedTask;
    }

    /// <summary>Answers during a lockout: 429 with <c>Retry-After</c> in seconds, no body.</summary>
    public static Task RefuseLockedAsync(HttpContext context, TimeSpan retryAfter)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.Response;
        response.Headers.Clear();
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers[HeaderNames.RetryAfter] = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        response.ContentLength = 0;
        return Task.CompletedTask;
    }

    /// <summary>A host value for logs: at most 100 characters, control characters replaced.</summary>
    public static string ForLog(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "(none)";
        }

        var shortened = value.Length <= 100 ? value : value[..100] + "...";
        return string.Concat(shortened.Select(c => char.IsControl(c) ? '?' : c));
    }

    private static (string Host, int? Port)? ParseHost(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return null;
        }

        var host = HostString.FromUriComponent(entry.Trim());
        return host.HasValue && host.Host.Length > 0 ? (host.Host, host.Port) : null;
    }
}
