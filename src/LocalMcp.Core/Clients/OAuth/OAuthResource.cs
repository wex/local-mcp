namespace LocalMcp.Core.Clients.OAuth;

/// <summary>
/// RFC 8707 resource indicators: the canonical form an access token's audience is stored
/// and compared in (scheme and host in lower case, the port only when not the default, the
/// path without a trailing slash, no query or fragment).
/// </summary>
public static class OAuthResource
{
    /// <summary>Longest resource value the server accepts.</summary>
    public const int MaxLength = 2048;

    /// <summary>The canonical form of <paramref name="resource"/>, or null when it is not a usable resource indicator.</summary>
    public static string? Canonical(string? resource)
    {
        if (string.IsNullOrEmpty(resource)
            || resource.Length > MaxLength
            || resource.Contains('#', StringComparison.Ordinal)
            || !Uri.TryCreate(resource, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return Canonical(uri);
    }

    /// <inheritdoc cref="Canonical(string?)"/>
    public static string? Canonical(Uri? resource)
    {
        if (resource is null
            || !resource.IsAbsoluteUri
            || (resource.Scheme != Uri.UriSchemeHttps && resource.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(resource.UserInfo)
            || !string.IsNullOrEmpty(resource.Query)
            || !string.IsNullOrEmpty(resource.Fragment))
        {
            return null;
        }

        // Scheme and host come back in lower case; a default port is left out.
        var server = resource.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped).ToLowerInvariant();
        var path = resource.GetComponents(UriComponents.Path | UriComponents.KeepDelimiter, UriFormat.UriEscaped).TrimEnd('/');
        return server + path;
    }
}
