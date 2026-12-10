namespace LocalMcp.Core.Clients.OAuth;

/// <summary>
/// The hosts an authorization code may be sent to (decision 0001, 4.4): a client registered
/// through a client ID metadata document or dynamic client registration is accepted only
/// for redirect URIs on one of these hosts. The list ships with the app; adding hosts
/// (Microsoft's callbacks once recorded, or the user's own) is a follow-up.
/// </summary>
public static class OAuthRedirectHosts
{
    /// <summary>
    /// The built-in hosts, for the Clients page to show: ChatGPT
    /// (<c>https://chatgpt.com/connector_platform_oauth_redirect</c>) and Claude
    /// (<c>https://claude.ai/api/mcp/auth_callback</c>; <c>claude.com</c> for its newer domain).
    /// </summary>
    public static IReadOnlyList<string> BuiltIn { get; } = ["chatgpt.com", "claude.ai", "claude.com"];

    /// <summary>Longest redirect URI the server accepts.</summary>
    public const int MaxRedirectUriLength = 2048;

    /// <summary>
    /// Whether <paramref name="redirectUri"/> may receive authorization codes: an absolute
    /// <c>https</c> URI on the default port whose host is exactly one of <see cref="BuiltIn"/>
    /// (no subdomains), without user info or fragment, written in printable ASCII.
    /// </summary>
    public static bool IsAllowed(string? redirectUri) => Host(redirectUri) is not null;

    /// <summary>The allowed host of <paramref name="redirectUri"/> in lower case, or null when it is not allowed (<see cref="IsAllowed"/>).</summary>
    public static string? Host(string? redirectUri)
    {
        if (string.IsNullOrEmpty(redirectUri)
            || redirectUri.Length > MaxRedirectUriLength
            || redirectUri.Any(c => c is <= ' ' or > '~') // printable ASCII only: nothing that could split a Location header
            || !Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || redirectUri.Contains('#', StringComparison.Ordinal)
            || uri.HostNameType != UriHostNameType.Dns)
        {
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return BuiltIn.Contains(host, StringComparer.Ordinal) ? host : null;
    }
}
