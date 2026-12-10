using System.Collections.Frozen;

namespace LocalMcp.Core.Apis;

/// <summary>
/// Which request headers an agent or the user may set, and which response headers reach the
/// agent (PLAN 7g, "Headers").
/// </summary>
internal static class ApiHeaderRules
{
    /// <summary>The longest header value the app sends on anyone's behalf.</summary>
    public const int MaxValueLength = 8192;

    /// <summary>Request headers an agent may always set.</summary>
    public static readonly IReadOnlyList<string> SafeRequestHeaders = ["Accept", "Accept-Language", "If-None-Match"];

    /// <summary>
    /// Headers that only the app sets (authentication, <c>Host</c>, <c>User-Agent</c>, framing) or
    /// never sends (cookies), and hop-by-hop headers. Neither an agent nor the user's default or
    /// allowed headers may name them; names starting with <c>Proxy-</c> or <c>Sec-</c> are refused too.
    /// </summary>
    private static readonly FrozenSet<string> Forbidden = new[]
    {
        "Authorization", "Proxy-Authorization", "Proxy-Authenticate", "Proxy-Connection", "WWW-Authenticate",
        "Cookie", "Cookie2", "Set-Cookie", "Set-Cookie2",
        "Host", "User-Agent", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "TE", "Trailer",
        "Upgrade", "Expect", "HTTP2-Settings", "Alt-Used",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Response headers kept for the agent, besides <c>RateLimit-*</c> and <c>X-RateLimit-*</c>.</summary>
    private static readonly FrozenSet<string> Kept = new[]
    {
        "Content-Type", "Link", "ETag", "Location", "Retry-After", "RateLimit", "RateLimit-Policy",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a header name made of RFC 9110 <c>tchar</c>s, at most 256 long.</summary>
    public static bool IsToken(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsForbidden(string name) =>
        Forbidden.Contains(name)
        || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase);

    /// <summary>A header value without line breaks or other control characters (a tab is allowed).</summary>
    public static bool IsValidValue(string? value)
    {
        if (value is null || value.Length > MaxValueLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if ((c < 0x20 && c != '\t') || c == 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsKeptResponseHeader(string name) =>
        Kept.Contains(name)
        || name.StartsWith("RateLimit-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-RateLimit-", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when an agent may set <paramref name="name"/> on a request to a source that allows <paramref name="allowed"/>.</summary>
    public static bool AgentMaySet(string name, IReadOnlyList<string> allowed) =>
        SafeRequestHeaders.Contains(name, StringComparer.OrdinalIgnoreCase)
        || allowed.Contains(name, StringComparer.OrdinalIgnoreCase);
}
