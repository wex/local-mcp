using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Clients.OAuth;

/// <summary>How a client registered through dynamic client registration authenticates at the token endpoint.</summary>
public enum OAuthClientAuthMethod
{
    /// <summary>A public client: no secret; PKCE protects the code.</summary>
    None,

    /// <summary><c>client_secret_post</c>: the secret in the form body.</summary>
    ClientSecretPost,

    /// <summary><c>client_secret_basic</c>: the secret in an HTTP Basic header.</summary>
    ClientSecretBasic,
}

/// <summary>A client registered through dynamic client registration (RFC 7591). Not yet approved by the user.</summary>
/// <param name="ClientId">The issued client id (not secret).</param>
/// <param name="ClientName">The name it registered with, cleaned; display only, not verified.</param>
/// <param name="RedirectUris">Its redirect URIs, each on an allowed host (<see cref="OAuthRedirectHosts"/>) when it registered.</param>
/// <param name="AuthMethod">How it authenticates at the token endpoint.</param>
/// <param name="RegisteredAt">When it registered.</param>
public sealed record OAuthRegistration(string ClientId, string ClientName, IReadOnlyList<string> RedirectUris, OAuthClientAuthMethod AuthMethod, DateTimeOffset RegisteredAt)
{
    /// <summary>Whether the client has a secret (a confidential client).</summary>
    public bool IsConfidential => AuthMethod != OAuthClientAuthMethod.None;
}

/// <summary>
/// A registration just made: <see cref="ClientSecret"/> is returned to the client once and only
/// its hash is kept. <see cref="ToString"/> leaves the secret out.
/// </summary>
public sealed class NewOAuthRegistration
{
    public NewOAuthRegistration(OAuthRegistration registration, string? clientSecret)
    {
        ArgumentNullException.ThrowIfNull(registration);
        Registration = registration;
        ClientSecret = clientSecret;
    }

    public OAuthRegistration Registration { get; }

    /// <summary>The client secret of a confidential client, or null for a public one.</summary>
    public string? ClientSecret { get; }

    public override string ToString() => $"{Registration.ClientId} (secret hidden)";
}

/// <summary>
/// Tokens just issued: the values exist only here and in the token response; the store keeps
/// hashes. <see cref="ToString"/> leaves the values out.
/// </summary>
public sealed class OAuthTokens
{
    public OAuthTokens(OAuthClient client, Guid familyId, string accessToken, string refreshToken, TimeSpan accessTokenLifetime)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(accessToken);
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        Client = client;
        FamilyId = familyId;
        AccessToken = accessToken;
        RefreshToken = refreshToken;
        AccessTokenLifetime = accessTokenLifetime;
    }

    /// <summary>The approved client the tokens belong to.</summary>
    public OAuthClient Client { get; }

    /// <summary>The grant (refresh-token family) the tokens belong to.</summary>
    public Guid FamilyId { get; }

    public string AccessToken { get; }

    public string RefreshToken { get; }

    public TimeSpan AccessTokenLifetime { get; }

    public override string ToString() => $"tokens of {Client.Label} (values hidden)";
}

/// <summary>Outcome of a refresh: new tokens, or why there are none.</summary>
public enum OAuthRefreshStatus
{
    /// <summary>Rotated: <see cref="OAuthRefreshResult.Tokens"/> holds the new pair; the old refresh token is dead.</summary>
    Issued,

    /// <summary>Unknown, expired, for another client or another resource, or its client was revoked.</summary>
    Invalid,

    /// <summary>A refresh token that had already been rotated: the whole family has been revoked.</summary>
    Reused,
}

/// <summary>Result of <see cref="OAuthGrantStore.RefreshAsync"/>.</summary>
public sealed record OAuthRefreshResult(OAuthRefreshStatus Status, OAuthTokens? Tokens)
{
    public static OAuthRefreshResult Invalid { get; } = new(OAuthRefreshStatus.Invalid, null);

    public static OAuthRefreshResult Reused { get; } = new(OAuthRefreshStatus.Reused, null);

    /// <summary>
    /// Whether the tokens were issued for the previous refresh token within the grace period
    /// (<see cref="OAuthGrantStore.RefreshGracePeriod"/>), a client retrying after a lost response.
    /// </summary>
    public bool Retried { get; init; }

    public override string ToString() => Status.ToString();
}
