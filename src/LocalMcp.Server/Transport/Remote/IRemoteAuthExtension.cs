using Microsoft.AspNetCore.Routing;

namespace LocalMcp.Server.Transport.Remote;

/// <summary>A verified remote client: a remote token or an OAuth client the user approved.</summary>
/// <param name="Id">Principal id: the remote token's id or the OAuth client's id. Its policy and its app session are keyed by it.</param>
/// <param name="Label">Shown in the activity log and approval prompts.</param>
public sealed record RemotePrincipal(Guid Id, string Label);

/// <summary>
/// Lets the built-in OAuth authorization server (WP 5C) serve on the remote listener
/// (WP 5A) without owning it (decision 0001, 4.4). With an extension registered, the remote
/// listener serves RFC 9728 protected resource metadata naming <see cref="Issuer"/>, answers
/// a request without a valid credential with <c>401</c> and
/// <c>WWW-Authenticate: Bearer resource_metadata="..."</c>, and asks the extension about
/// bearer tokens that are not remote client tokens. Register at most one, with <c>TryAddSingleton</c>.
/// </summary>
public interface IRemoteAuthExtension
{
    /// <summary>The authorization server's issuer for <paramref name="publicBaseUrl"/> (the configured public URL), e.g. <c>https://host/</c>.</summary>
    Uri Issuer(Uri publicBaseUrl);

    /// <summary>
    /// Maps the authorization server's endpoints (AS metadata, authorize, token, registration)
    /// on the remote listener. They are exempt from the bearer check but not from the
    /// listener's Host check and failed-attempt lockout.
    /// </summary>
    void MapEndpoints(IEndpointRouteBuilder endpoints);

    /// <summary>
    /// The client an access token belongs to, or null when it is not valid (unknown, expired,
    /// revoked, or issued for another <paramref name="resource"/>). Records the use.
    /// </summary>
    /// <param name="accessToken">The bearer value as presented.</param>
    /// <param name="resource">The MCP endpoint's canonical URL (public base URL + <c>/mcp</c>), which the token's audience must match (RFC 8707).</param>
    Task<RemotePrincipal?> ValidateAccessTokenAsync(string accessToken, Uri resource, CancellationToken cancellationToken);
}
