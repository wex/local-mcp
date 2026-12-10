using System.Globalization;
using System.Net;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

/// <summary>
/// A request URL that passed the guard: on the source's origin, under its base path and (when
/// asked) its allowed paths. <see cref="Text"/> has no authentication in it.
/// </summary>
/// <param name="Text">The absolute URL as sent, without an API key parameter.</param>
/// <param name="Relative">The canonical path relative to the base: empty for the base itself, else starting with '/'.</param>
/// <param name="Query">The encoded query without '?' and without the API key parameter; empty when there is none.</param>
internal sealed record ApiTarget(string Text, string Relative, string Query)
{
    public Uri Uri { get; } = new(Text, UriKind.Absolute);
}

/// <summary>
/// The URL guard (PLAN 7g, "Only the configured place"): agents give a path relative to the
/// base, never a URL; the app joins and normalises it and refuses anything that could leave
/// the configured origin, base path or allowed paths.
/// </summary>
/// <remarks>
/// Canonical paths: <c>%XX</c> escapes are upper case, escaped unreserved letters, digits,
/// <c>-</c>, <c>_</c> and <c>~</c> are decoded, and anything outside the RFC 3986 path
/// characters (spaces, non-ASCII letters) is UTF-8 percent-encoded. Refused: <c>.</c> and
/// <c>..</c> segments, empty segments (<c>//</c>), backslashes, <c>?</c>, <c>#</c>, control
/// characters, <c>://</c>, and escapes of <c>/</c>, <c>\</c>, <c>.</c>, <c>%</c> or control
/// characters, or escapes that are not valid UTF-8 (overlong forms). Allowed-path prefixes
/// match on segment boundaries and case-sensitively.
/// </remarks>
internal static class ApiUrls
{
    public const int MaxPathLength = 2048;
    public const int MaxQueryParameters = 200;
    public const int MaxQueryLength = 16 * 1024;
    public const string Redacted = "[redacted]";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>True for <c>localhost</c>, 127.0.0.0/8 and <c>::1</c>.</summary>
    public static bool IsLoopback(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    /// <summary>An absolute <c>https</c> URL, or <c>http</c> to a loopback address, without user info or fragment.</summary>
    public static bool IsAllowedEndpoint(string? text, bool allowQuery, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxPathLength || HasControlOrSpace(text)
            || !Uri.TryCreate(text, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        var schemeOk = parsed.Scheme == Uri.UriSchemeHttps || (parsed.Scheme == Uri.UriSchemeHttp && IsLoopback(parsed));
        if (!schemeOk || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0 || text.Contains('#', StringComparison.Ordinal)
            || (!allowQuery && (parsed.Query.Length > 0 || text.Contains('?', StringComparison.Ordinal)))
            || string.IsNullOrEmpty(parsed.IdnHost))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>True when <paramref name="a"/> and <paramref name="b"/> have the same scheme, host and port.</summary>
    public static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    /// <summary>
    /// The canonical form of a path relative to the base (empty, or starting with '/'), or null
    /// with the reason in <paramref name="problem"/>.
    /// </summary>
    public static string? Canonicalize(string? path, out string? problem)
    {
        problem = null;
        if (path is null)
        {
            return string.Empty;
        }

        if (path.Length > MaxPathLength)
        {
            problem = $"it is longer than {MaxPathLength} characters";
            return null;
        }

        foreach (var c in path)
        {
            if (char.IsControl(c))
            {
                problem = "it contains a control character";
                return null;
            }
        }

        if (path.Contains('\\', StringComparison.Ordinal))
        {
            problem = "it contains a backslash";
            return null;
        }

        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains("://", StringComparison.Ordinal))
        {
            problem = "give a path relative to the API's base URL, not a URL";
            return null;
        }

        if (path.Contains('?', StringComparison.Ordinal))
        {
            problem = "it contains '?': give query parameters separately, not in the path";
            return null;
        }

        if (path.Contains('#', StringComparison.Ordinal))
        {
            problem = "it contains a fragment ('#')";
            return null;
        }

        if (path.Length == 0)
        {
            return string.Empty;
        }

        var segments = (path[0] == '/' ? path[1..] : path).Split('/');
        var builder = new StringBuilder(path.Length + 8);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.Length == 0 && i < segments.Length - 1)
            {
                problem = "it has an empty segment ('//')";
                return null;
            }

            var canonical = CanonicalSegment(segment, out problem);
            if (canonical is null)
            {
                return null;
            }

            builder.Append('/').Append(canonical);
        }

        return builder.ToString();
    }

    /// <summary>An allowed-path or read-POST prefix in canonical form without a trailing '/', or null when invalid.</summary>
    public static string? NormalizePrefix(string? prefix, out string? problem)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            problem = "it is empty";
            return null;
        }

        var canonical = Canonicalize(prefix.Trim(), out problem);
        if (canonical is null)
        {
            return null;
        }

        var trimmed = canonical.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    /// <summary>True when the canonical <paramref name="relative"/> path is <paramref name="prefix"/> or below it.</summary>
    public static bool UnderPrefix(string relative, string prefix)
    {
        if (prefix == "/")
        {
            return true;
        }

        return string.Equals(relative, prefix, StringComparison.Ordinal)
            || (relative.Length > prefix.Length && relative.StartsWith(prefix, StringComparison.Ordinal) && relative[prefix.Length] == '/');
    }

    /// <summary>True when <paramref name="relative"/> is under one of <paramref name="prefixes"/> (any path when there are none and <paramref name="emptyAllowsAll"/>).</summary>
    public static bool UnderAny(string relative, IReadOnlyList<string> prefixes, bool emptyAllowsAll)
    {
        if (prefixes.Count == 0)
        {
            return emptyAllowsAll;
        }

        foreach (var prefix in prefixes)
        {
            var normalized = NormalizePrefix(prefix, out _);
            if (normalized is not null && UnderPrefix(relative, normalized))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The source's base URL, checked again (a caller may hand over a source the store never saw).</summary>
    public static Uri BaseOf(ApiSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!IsAllowedEndpoint(source.BaseUrl, allowQuery: false, out var uri))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The base URL of the API '{source.Name}' is not valid; fix it in the app.");
        }

        return uri!;
    }

    /// <summary>
    /// Joins <paramref name="path"/> to the base and checks it. Throws <see cref="ErrorCode.Usage"/>
    /// for anything the guard refuses.
    /// </summary>
    public static ApiTarget Build(ApiSource source, string? path, IReadOnlyList<KeyValuePair<string, string>>? query, bool checkAllowedPaths)
    {
        var baseUri = BaseOf(source);
        var relative = Canonicalize(path, out var problem)
            ?? throw new LocalMcpException(ErrorCode.Usage, $"The path '{Shorten(path)}' cannot be used: {problem}.");
        if (checkAllowedPaths)
        {
            RequireAllowed(source, relative);
        }

        var queryText = BuildQuery(source, query);
        return Assemble(source, baseUri, relative, queryText);
    }

    /// <summary>
    /// A URL from the API itself (a redirect's <c>Location</c> or a <c>Link</c> header), resolved
    /// against <paramref name="current"/>; null when it leaves the origin, the base path or the
    /// allowed paths, or fails the path rules.
    /// </summary>
    public static ApiTarget? FromApi(ApiSource source, Uri current, string location, bool checkAllowedPaths)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrWhiteSpace(location) || HasControl(location) || location.Contains('\\', StringComparison.Ordinal)
            || !Uri.TryCreate(current, location.Trim(), out var target) || !target.IsAbsoluteUri)
        {
            return null;
        }

        var baseUri = BaseOf(source);
        if (!SameOrigin(target, baseUri) || target.UserInfo.Length > 0)
        {
            return null;
        }

        var basePath = baseUri.AbsolutePath;
        var trimmedBase = basePath.TrimEnd('/');
        var path = target.AbsolutePath;
        string remainder;
        if (string.Equals(path, basePath, StringComparison.Ordinal) || string.Equals(path, trimmedBase, StringComparison.Ordinal))
        {
            remainder = string.Empty;
        }
        else if (path.StartsWith(trimmedBase + "/", StringComparison.Ordinal))
        {
            remainder = path[trimmedBase.Length..];
        }
        else
        {
            return null;
        }

        var relative = Canonicalize(remainder, out _);
        if (relative is null || (checkAllowedPaths && !UnderAny(relative, source.AllowedPaths, emptyAllowsAll: true)))
        {
            return null;
        }

        var query = target.Query.StartsWith('?') ? target.Query[1..] : target.Query;
        if (HasControlOrSpace(query) || query.Length > MaxQueryLength)
        {
            return null;
        }

        return Assemble(source, baseUri, relative, WithoutParameter(query, AuthQueryName(source)));
    }

    /// <summary>The URL for approval prompts and the activity log: the API key parameter shows as <c>[redacted]</c>.</summary>
    public static string Display(ApiSource source, ApiTarget target) =>
        AuthQueryName(source) is { } name ? Append(target, Uri.EscapeDataString(name) + "=" + Redacted) : target.Text;

    /// <summary>The URL to send: with the API key parameter when the source uses one.</summary>
    public static Uri ForSending(ApiSource source, ApiTarget target, string? secret) =>
        AuthQueryName(source) is { } name && secret is not null
            ? new Uri(Append(target, Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(secret)), UriKind.Absolute)
            : target.Uri;

    /// <summary>The query parameters of an encoded query string, decoded ('+' as a space).</summary>
    public static List<KeyValuePair<string, string>> ParseQuery(string query)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(query))
        {
            return pairs;
        }

        foreach (var part in query.TrimStart('?').Split('&'))
        {
            if (part.Length == 0)
            {
                continue;
            }

            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var key = equals < 0 ? part : part[..equals];
            var value = equals < 0 ? string.Empty : part[(equals + 1)..];
            pairs.Add(new(Decode(key), Decode(value)));
        }

        return pairs;
    }

    /// <summary>The first part of <paramref name="text"/>, for a message.</summary>
    public static string Shorten(string? text, int max = 120) =>
        text is null ? string.Empty : text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "...");

    private static string? AuthQueryName(ApiSource source) =>
        source.Auth.Kind == ApiAuthKind.ApiKeyQuery && !string.IsNullOrEmpty(source.Auth.Name) ? source.Auth.Name : null;

    private static void RequireAllowed(ApiSource source, string relative)
    {
        if (!UnderAny(relative, source.AllowedPaths, emptyAllowsAll: true))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"The path '{(relative.Length == 0 ? "/" : relative)}' is not under the paths the API '{source.Name}' allows: {string.Join(", ", source.AllowedPaths)}.");
        }
    }

    private static string BuildQuery(ApiSource source, IReadOnlyList<KeyValuePair<string, string>>? query)
    {
        if (query is null || query.Count == 0)
        {
            return string.Empty;
        }

        if (query.Count > MaxQueryParameters)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"At most {MaxQueryParameters} query parameters can be sent.");
        }

        var authName = AuthQueryName(source);
        var builder = new StringBuilder();
        foreach (var (key, value) in query)
        {
            if (string.IsNullOrEmpty(key))
            {
                throw new LocalMcpException(ErrorCode.Usage, "A query parameter has an empty name.");
            }

            if (authName is not null && string.Equals(key, authName, StringComparison.OrdinalIgnoreCase))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"The query parameter '{key}' carries the API key, which local-mcp sets; leave it out.");
            }

            if (builder.Length > 0)
            {
                builder.Append('&');
            }

            builder.Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value ?? string.Empty));
        }

        if (builder.Length > MaxQueryLength)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The query is longer than {MaxQueryLength} characters.");
        }

        return builder.ToString();
    }

    private static ApiTarget Assemble(ApiSource source, Uri baseUri, string relative, string query)
    {
        var basePath = baseUri.AbsolutePath;
        var fullPath = relative.Length == 0 ? basePath : basePath.TrimEnd('/') + relative;
        var text = baseUri.GetLeftPart(UriPartial.Authority) + fullPath + (query.Length > 0 ? "?" + query : string.Empty);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || !SameOrigin(uri, baseUri)
            || uri.UserInfo.Length > 0
            || uri.Fragment.Length > 0
            || !string.Equals(uri.AbsolutePath, fullPath, StringComparison.Ordinal))
        {
            // Defence in depth: the canonical form above should never get here.
            throw new LocalMcpException(ErrorCode.Usage, $"The path '{Shorten(relative)}' cannot be used with the API '{source.Name}'.");
        }

        return new ApiTarget(text, relative, query);
    }

    private static string Append(ApiTarget target, string parameter) =>
        target.Text + (target.Query.Length > 0 ? "&" : "?") + parameter;

    private static string WithoutParameter(string query, string? name)
    {
        if (name is null || query.Length == 0)
        {
            return query;
        }

        var kept = query.Split('&').Where(part =>
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            var key = Decode(equals < 0 ? part : part[..equals]);
            return part.Length > 0 && !string.Equals(key, name, StringComparison.OrdinalIgnoreCase);
        });
        return string.Join('&', kept);
    }

    private static string Decode(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    /// <summary>One segment in canonical form, or null when the escapes in it are refused.</summary>
    private static string? CanonicalSegment(string segment, out string? problem)
    {
        problem = null;
        if (segment is "." or "..")
        {
            problem = "it has a '.' or '..' segment";
            return null;
        }

        // Decode once to check what the escapes stand for.
        var bytes = new List<byte>(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '%')
            {
                if (i + 2 >= segment.Length || !IsHex(segment[i + 1]) || !IsHex(segment[i + 2]))
                {
                    problem = "it has a '%' that is not followed by two hex digits";
                    return null;
                }

                var b = byte.Parse(segment.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (b is (byte)'/' or (byte)'\\' or (byte)'.' or (byte)'%' or < 0x20 or 0x7F)
                {
                    problem = "it has an encoded slash, backslash, dot, percent sign or control character";
                    return null;
                }

                bytes.Add(b);
                i += 2;
            }
            else if (char.IsSurrogate(c))
            {
                if (!char.IsHighSurrogate(c) || i + 1 >= segment.Length || !char.IsLowSurrogate(segment[i + 1]))
                {
                    problem = "it has an invalid character";
                    return null;
                }

                bytes.AddRange(Encoding.UTF8.GetBytes(segment.Substring(i, 2)));
                i++;
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString()));
            }
        }

        try
        {
            _ = StrictUtf8.GetString([.. bytes]);
        }
        catch (DecoderFallbackException)
        {
            problem = "its percent-encoding is not valid UTF-8";
            return null;
        }

        var builder = new StringBuilder(segment.Length + 8);
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (c == '%')
            {
                var b = byte.Parse(segment.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'~')
                {
                    builder.Append((char)b);
                }
                else
                {
                    builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }

                i += 2;
            }
            else if (IsPathChar(c))
            {
                builder.Append(c);
            }
            else
            {
                var length = char.IsHighSurrogate(c) ? 2 : 1;
                foreach (var b in Encoding.UTF8.GetBytes(segment.Substring(i, length)))
                {
                    builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }

                i += length - 1;
            }
        }

        var result = builder.ToString();
        if (result is "." or "..")
        {
            problem = "it has a '.' or '..' segment";
            return null;
        }

        return result;
    }

    /// <summary>RFC 3986 <c>pchar</c> without '%': unreserved, sub-delims, ':' and '@'.</summary>
    private static bool IsPathChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '!' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or ';' or '=' or ':' or '@';

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    private static bool HasControl(string text) => text.Any(char.IsControl);

    private static bool HasControlOrSpace(string text) => text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
}
