using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Clients.OAuth;

/// <summary>
/// The hosts an authorization code may be sent to (decision 0001, 4.4; PLAN 7e): a client
/// registered through a client ID metadata document or dynamic client registration, and every
/// authorization request, is accepted only for redirect URIs on one of these hosts. The list is
/// <see cref="BuiltIn"/> plus the user's <see cref="RemoteAccessOptions.ExtraRedirectHosts"/>
/// (Microsoft's hosts from <see cref="MicrosoftChoices"/> the user turned on, and exact hosts
/// the user added), read at every check, so a host taken off the list stops its clients at their
/// next authorization.
/// </summary>
public static class OAuthRedirectHosts
{
    /// <summary>
    /// The built-in hosts, for the Clients page to show: ChatGPT
    /// (<c>https://chatgpt.com/connector_platform_oauth_redirect</c>) and Claude
    /// (<c>https://claude.ai/api/mcp/auth_callback</c>; <c>claude.com</c> for its newer domain).
    /// </summary>
    public static IReadOnlyList<string> BuiltIn { get; } = ["chatgpt.com", "claude.ai", "claude.com"];

    /// <summary>
    /// Microsoft's documented OAuth redirect hosts, offered on the Clients page as choices that
    /// are off by default (PLAN 7e). None has been tried with a real account yet (decision 0001,
    /// 6.6), so the page says so. Checked against Microsoft Learn on 2026-12-10:
    /// <list type="bullet">
    /// <item><c>global.consent.azure-apim.net</c>: Copilot Studio and Power Platform custom
    /// connectors. Confirmed: OAuth 2.0 connectors use a per-connector redirect URI
    /// <c>https://global.consent.azure-apim.net/redirect/&lt;connector-id&gt;</c>. Which redirect
    /// Copilot Studio's "existing MCP server" wizard shows is not on Learn (it shows a callback URL
    /// after the connection is created); MCP there "relies on Power Platform connectors", so this
    /// host is expected but unconfirmed for that wizard. Sovereign clouds (GCC and others) are not
    /// documented and not offered.</item>
    /// <item><c>teams.microsoft.com</c>: Microsoft 365 Copilot declarative agents, API and MCP
    /// plugins with an OAuth client registered in the Teams developer portal. Confirmed: one fixed
    /// redirect URI, <c>https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect</c>. Which
    /// redirect URI Microsoft's enterprise token store sends at dynamic client registration is not
    /// documented (presumably the same).</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<RedirectHostChoice> MicrosoftChoices { get; } =
    [
        new(
            "global.consent.azure-apim.net",
            "Copilot Studio and Power Platform custom connectors",
            "https://global.consent.azure-apim.net/redirect/<connector-id>",
            new Uri("https://learn.microsoft.com/en-us/connectors/custom-connectors/"),
            Confirmed: true),
        new(
            "teams.microsoft.com",
            "Microsoft 365 Copilot agents and the Teams developer portal",
            "https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect",
            new Uri("https://learn.microsoft.com/en-us/plugins/plugin-authentication-oauth"),
            Confirmed: true),
    ];

    /// <summary>Longest redirect URI the server accepts.</summary>
    public const int MaxRedirectUriLength = 2048;

    /// <summary>Whether <paramref name="host"/> is one of <see cref="BuiltIn"/>.</summary>
    public static bool IsBuiltIn(string? host) => host is not null && BuiltIn.Contains(host, StringComparer.Ordinal);

    /// <summary>The allowed hosts for messages: the built-in ones, then <paramref name="extraHosts"/>, comma-separated.</summary>
    public static string Describe(IEnumerable<string>? extraHosts) =>
        string.Join(", ", BuiltIn.Concat((extraHosts ?? []).Where(h => !IsBuiltIn(h))));

    /// <summary>Whether <paramref name="redirectUri"/> may receive authorization codes, with only the built-in hosts allowed.</summary>
    public static bool IsAllowed(string? redirectUri) => Host(redirectUri) is not null;

    /// <summary>
    /// Whether <paramref name="redirectUri"/> may receive authorization codes: an absolute
    /// <c>https</c> URI on the default port whose host is exactly one of <see cref="BuiltIn"/> or
    /// <paramref name="extraHosts"/> (no subdomains), without user info or fragment, written in
    /// printable ASCII.
    /// </summary>
    public static bool IsAllowed(string? redirectUri, IEnumerable<string>? extraHosts) => Host(redirectUri, extraHosts) is not null;

    /// <summary>The built-in host of <paramref name="redirectUri"/> in lower case, or null.</summary>
    public static string? Host(string? redirectUri) => Host(redirectUri, null);

    /// <summary>The allowed host of <paramref name="redirectUri"/> in lower case, or null when it is not allowed (<see cref="IsAllowed(string?, IEnumerable{string}?)"/>).</summary>
    public static string? Host(string? redirectUri, IEnumerable<string>? extraHosts)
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
        if (IsBuiltIn(host))
        {
            return host;
        }

        // Only well-formed extra hosts count, whatever the caller passes (the settings are validated too).
        return extraHosts is not null && extraHosts.Any(h => RemoteAccessOptions.IsRedirectHostName(h) && string.Equals(h, host, StringComparison.Ordinal))
            ? host
            : null;
    }
}

/// <summary>A redirect host the Clients page offers as a choice (off until the user turns it on).</summary>
/// <param name="Host">The exact host name stored in <see cref="RemoteAccessOptions.ExtraRedirectHosts"/>.</param>
/// <param name="Product">The product that sends its users' codes there (English; the page has its own text).</param>
/// <param name="RedirectUri">The redirect URI the documentation gives, for the page to show.</param>
/// <param name="Documentation">Where Microsoft documents it.</param>
/// <param name="Confirmed">Whether the host was found in the documentation (as opposed to expected).</param>
public sealed record RedirectHostChoice(string Host, string Product, string RedirectUri, Uri Documentation, bool Confirmed);
