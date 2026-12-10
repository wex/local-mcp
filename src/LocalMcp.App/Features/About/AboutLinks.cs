using System.Text.RegularExpressions;

namespace LocalMcp.App.Features.About;

/// <summary>
/// The only web pages the About page opens (PLAN 7f): the repository, its releases, and a
/// contributor's GitHub profile. Everything is checked against these rules before it reaches
/// the browser, so a changed contributors file cannot make the app open another site.
/// </summary>
internal static partial class AboutLinks
{
    /// <summary>The repository on GitHub.</summary>
    public static Uri Repository { get; } = new("https://github.com/wex/local-mcp");

    /// <summary>The repository's releases (release notes and downloads).</summary>
    public static Uri Releases { get; } = new("https://github.com/wex/local-mcp/releases");

    /// <summary>Whether <paramref name="url"/> is the repository, its releases or a GitHub profile.</summary>
    public static bool IsAllowed(Uri? url) =>
        url is not null
        && url.IsAbsoluteUri
        && (string.Equals(url.OriginalString, Repository.OriginalString, StringComparison.Ordinal)
            || string.Equals(url.OriginalString, Releases.OriginalString, StringComparison.Ordinal)
            || ProfileLogin(url) is not null);

    /// <summary>Whether <paramref name="login"/> looks like a GitHub user name.</summary>
    public static bool IsLogin(string? login) => login is not null && LoginPattern().IsMatch(login);

    /// <summary>
    /// The login of a GitHub profile address (<c>https://github.com/&lt;login&gt;</c>, nothing
    /// else: no port, user info, query or fragment), or null.
    /// </summary>
    public static string? ProfileLogin(Uri? url)
    {
        if (url is null
            || !url.IsAbsoluteUri
            || url.Scheme != Uri.UriSchemeHttps
            || !string.Equals(url.Host, "github.com", StringComparison.Ordinal)
            || !url.IsDefaultPort
            || url.UserInfo.Length != 0
            || url.Query.Length != 0
            || url.Fragment.Length != 0
            || !string.Equals(url.OriginalString, url.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = url.AbsolutePath;
        return path.Length > 1 && path[0] == '/' && IsLogin(path[1..]) ? path[1..] : null;
    }

    // GitHub logins: letters, digits and hyphens, at most 39 characters, not starting with a hyphen.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}$", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();
}
