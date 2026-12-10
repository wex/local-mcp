using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Clients.OAuth;

/// <summary>
/// The built-in authorization server's state (decision 0001, 4.4 phase 2) and the
/// <see cref="IOAuthClientStore"/> of the Clients page: dynamic client registrations, the
/// clients the user approved, their grants (refresh-token families) and access tokens. One
/// file, <c>oauth-grants.dat</c> in <see cref="AppPaths.SettingsDirectory"/>: a format byte and
/// a DPAPI blob (current user, its own entropy) of JSON.
/// </summary>
/// <remarks>
/// <para>No token or secret is ever stored: only SHA-256 hashes of values that are 32 random
/// bytes each, compared with <see cref="CryptographicOperations.FixedTimeEquals"/> against every
/// stored hash without stopping at a match. Values never appear in messages, logs or
/// <c>ToString()</c>.</para>
/// <para>Access tokens live <see cref="AccessTokenLifetime"/> and are bound to one resource
/// (RFC 8707). Refresh tokens live <see cref="RefreshTokenLifetime"/> from their issue and rotate
/// on every use; presenting a rotated one revokes its whole family (OAuth 2.1, 4.3.1), with one
/// exception, the grace period (<see cref="RefreshGracePeriod"/>): a client whose refresh
/// response was lost may present the token it just rotated once more (see
/// <see cref="RefreshAsync"/>).</para>
/// <para>A file that cannot be read or decrypted is never overwritten: every member fails with
/// <see cref="ErrorCode.Internal"/> until the user moves it away, so OAuth clients are refused
/// meanwhile.</para>
/// </remarks>
public sealed class OAuthGrantStore : IOAuthClientStore, IDisposable
{
    public const string FileName = "oauth-grants.dat";

    /// <summary>Prefix of access tokens, so a leaked one is recognisable (secret scanners).</summary>
    public const string AccessTokenPrefix = "lmcp_at_";

    /// <summary>Prefix of refresh tokens.</summary>
    public const string RefreshTokenPrefix = "lmcp_rt_";

    /// <summary>Prefix of issued client secrets.</summary>
    public const string ClientSecretPrefix = "lmcp_cs_";

    /// <summary>Prefix of client ids issued by dynamic client registration.</summary>
    public const string ClientIdPrefix = "lmcp_client_";

    /// <summary>Longest token or secret value that is hashed at all; longer ones are refused at once.</summary>
    public const int MaxSecretLength = 128;

    /// <summary>Most redirect URIs one registration may have.</summary>
    public const int MaxRedirectUris = 10;

    /// <summary>Most registrations that no approved client uses yet; more are refused until they expire.</summary>
    public const int MaxPendingRegistrations = 20;

    /// <summary>Most rotated refresh-token hashes kept per family (for reuse detection), newest first.</summary>
    internal const int MaxRotatedPerFamily = 100;

    /// <summary>Most live access tokens per family; the oldest is dropped first.</summary>
    internal const int MaxAccessTokensPerFamily = 10;

    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);

    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// How long after its rotation the immediately previous refresh token is still accepted,
    /// once, while its successor is unused (a retry after a lost token response). Fixed, not a
    /// setting (PLAN 7e).
    /// </summary>
    public static readonly TimeSpan RefreshGracePeriod = TimeSpan.FromMinutes(2);

    /// <summary>A registration no client was approved with is forgotten after this long.</summary>
    public static readonly TimeSpan PendingRegistrationLifetime = TimeSpan.FromHours(24);

    private const byte FormatVersion = 1;

    private const int SecretBytes = 32;

    private static readonly byte[] Entropy = "local-mcp/oauth-grants/v1"u8.ToArray();

    private readonly TimeProvider _time;
    private readonly IClientPolicyStore? _policies;
    private readonly IRemoteAccessSettings? _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GrantsFileDto? _state;

    /// <param name="paths">Where the file lives.</param>
    /// <param name="time">Clock for lifetimes and last-used times.</param>
    /// <param name="policies">
    /// The client policy store (WP 5B), taken as a sequence so the store resolves in hosts
    /// without one. Without it, approving fails and revoking leaves policies alone.
    /// </param>
    public OAuthGrantStore(AppPaths paths, TimeProvider time, IEnumerable<IClientPolicyStore> policies)
        : this(paths, time, policies, [])
    {
    }

    /// <param name="paths">Where the file lives.</param>
    /// <param name="time">Clock for lifetimes and last-used times.</param>
    /// <param name="policies">The client policy store (WP 5B), as a sequence; see the other constructor.</param>
    /// <param name="settings">
    /// The remote access settings, whose <see cref="RemoteAccessOptions.ExtraRedirectHosts"/> are
    /// read at every registration and approval. Without them only the built-in hosts are allowed.
    /// </param>
    public OAuthGrantStore(AppPaths paths, TimeProvider time, IEnumerable<IClientPolicyStore> policies, IEnumerable<IRemoteAccessSettings> settings)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(settings);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
        _time = time;
        _policies = policies.LastOrDefault();
        _settings = settings.LastOrDefault();
    }

    /// <summary>The user's extra redirect hosts as they are now (none without settings).</summary>
    public IReadOnlyList<string> ExtraRedirectHosts() => _settings?.Current.ExtraRedirectHosts ?? [];

    /// <inheritdoc/>
    /// <remarks>Also raised when a grant is revoked because a rotated refresh token came back.</remarks>
    public event EventHandler? Changed;

    public string FilePath { get; }

    public async Task<IReadOnlyList<OAuthClient>> ListAsync(CancellationToken cancellationToken = default)
    {
        RequireWindows();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
            return state.Clients.OrderBy(c => c.CreatedAt).Select(c => c.ToClient()).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Registers a client (RFC 7591). Fails with <see cref="ErrorCode.Usage"/> when a redirect URI
    /// is not allowed (<see cref="OAuthRedirectHosts"/>) or there are none or too many, and with
    /// <see cref="ErrorCode.LimitExceeded"/> when <see cref="MaxPendingRegistrations"/> are waiting.
    /// </summary>
    public async Task<NewOAuthRegistration> RegisterAsync(
        string? clientName,
        IReadOnlyList<string> redirectUris,
        OAuthClientAuthMethod authMethod,
        CancellationToken cancellationToken = default)
    {
        RequireWindows();
        ArgumentNullException.ThrowIfNull(redirectUris);
        if (redirectUris.Count is 0 or > MaxRedirectUris)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"A client needs between 1 and {MaxRedirectUris} redirect URIs.");
        }

        var extraHosts = ExtraRedirectHosts();
        if (redirectUris.Any(u => !OAuthRedirectHosts.IsAllowed(u, extraHosts)))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"A redirect URI is not on a host local-mcp sends authorization codes to ({OAuthRedirectHosts.Describe(extraHosts)}).");
        }

        var clientId = ClientIdPrefix + Base64Url(RandomNumberGenerator.GetBytes(18));
        var secret = authMethod == OAuthClientAuthMethod.None ? null : ClientSecretPrefix + Base64Url(RandomNumberGenerator.GetBytes(SecretBytes));
        var stored = new StoredRegistration
        {
            ClientId = clientId,
            ClientName = OAuthText.CleanName(clientName) ?? string.Empty,
            RedirectUris = redirectUris.Distinct(StringComparer.Ordinal).ToList(),
            AuthMethod = authMethod,
            SecretHash = secret is null ? null : Hash(secret),
            RegisteredAt = TruncateToSecond(_time.GetUtcNow()),
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = Clone(await LoadAsync(cancellationToken).ConfigureAwait(false));
            Prune(next);
            if (next.Registrations.Count(r => !IsUsed(next, r.ClientId)) >= MaxPendingRegistrations)
            {
                throw new LocalMcpException(ErrorCode.LimitExceeded, "Too many clients have registered without being approved. Try again later.");
            }

            next.Registrations.Add(stored);
            await CommitAsync(next, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return new NewOAuthRegistration(stored.ToRegistration(), secret);
    }

    /// <summary>The registration with <paramref name="clientId"/>, or null (unknown, or expired unapproved).</summary>
    public async Task<OAuthRegistration?> FindRegistrationAsync(string clientId, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        if (string.IsNullOrEmpty(clientId))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var registration = state.Registrations.Find(r => string.Equals(r.ClientId, clientId, StringComparison.Ordinal));
            return registration is null || IsExpiredPending(state, registration, _time.GetUtcNow()) ? null : registration.ToRegistration();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether <paramref name="presentedSecret"/> is the secret of the confidential client <paramref name="clientId"/>.</summary>
    public async Task<bool> VerifyClientSecretAsync(string clientId, string? presentedSecret, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(presentedSecret) || presentedSecret.Length > MaxSecretLength)
        {
            return false;
        }

        var hash = Hash(presentedSecret);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var registration = state.Registrations.Find(r => string.Equals(r.ClientId, clientId, StringComparison.Ordinal));
            if (registration?.SecretHash is not { Length: 32 } stored || IsExpiredPending(state, registration, _time.GetUtcNow()))
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(stored, hash);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records the user's approval of <paramref name="clientId"/> as a new principal, and saves its
    /// <paramref name="policy"/> under the principal's id. Fails with <see cref="ErrorCode.Usage"/>
    /// on an invalid label (<see cref="ClientTokenLabels.Check"/>), a redirect URI that is not
    /// allowed, or a registration that no longer exists.
    /// </summary>
    public async Task<OAuthClient> ApproveAsync(
        string clientId,
        string? clientName,
        string redirectUri,
        string label,
        ClientPolicy policy,
        CancellationToken cancellationToken = default)
    {
        RequireWindows();
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        ArgumentNullException.ThrowIfNull(policy);
        if (ClientTokenLabels.Check(label) is { } problem)
        {
            throw new LocalMcpException(ErrorCode.Usage, problem);
        }

        var extraHosts = ExtraRedirectHosts();
        var host = OAuthRedirectHosts.Host(redirectUri, extraHosts)
            ?? throw new LocalMcpException(
                ErrorCode.Usage,
                $"The redirect URI is not on a host local-mcp sends authorization codes to ({OAuthRedirectHosts.Describe(extraHosts)}).");
        var policies = _policies ?? throw new LocalMcpException(ErrorCode.Internal, "Client policies are not available, so a client cannot be approved.");
        var stored = new StoredClient
        {
            Id = Guid.NewGuid(),
            Label = label,
            ClientName = OAuthText.CleanName(clientName) ?? string.Empty,
            ClientId = clientId,
            RedirectUri = redirectUri,
            RedirectHost = host,
            CreatedAt = TruncateToSecond(_time.GetUtcNow()),
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = Clone(await LoadAsync(cancellationToken).ConfigureAwait(false));
            Prune(next);
            if (!clientId.StartsWith("https://", StringComparison.Ordinal)
                && !next.Registrations.Exists(r => string.Equals(r.ClientId, clientId, StringComparison.Ordinal)))
            {
                throw new LocalMcpException(ErrorCode.Usage, "The client's registration has expired. Connect it again.");
            }

            // The policy first: if the grant cannot be written, an unused policy is harmless,
            // whereas a client saved without its policy would still get the default (nothing).
            await policies.SaveAsync(stored.Id, policy, cancellationToken).ConfigureAwait(false);
            next.Clients.Add(stored);
            try
            {
                await CommitAsync(next, cancellationToken).ConfigureAwait(false);
            }
            catch (LocalMcpException)
            {
                await policies.RemoveAsync(stored.Id, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return stored.ToClient();
    }

    /// <summary>
    /// Starts a grant for the approved client <paramref name="principalId"/>: a new refresh-token
    /// family and an access token, both bound to <paramref name="resource"/>. Null when the
    /// client has been revoked or its <paramref name="clientId"/> does not match.
    /// </summary>
    public async Task<OAuthTokens?> IssueAsync(Guid principalId, string clientId, string resource, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        var canonical = OAuthResource.Canonical(resource) ?? throw new ArgumentException("Not a resource indicator.", nameof(resource));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = Clone(await LoadAsync(cancellationToken).ConfigureAwait(false));
            Prune(next);
            var client = next.Clients.Find(c => c.Id == principalId);
            if (client is null || !string.Equals(client.ClientId, clientId, StringComparison.Ordinal))
            {
                return null;
            }

            var now = _time.GetUtcNow();
            var refresh = RefreshTokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(SecretBytes));
            var family = new StoredFamily
            {
                Id = Guid.NewGuid(),
                PrincipalId = principalId,
                Resource = canonical,
                Hash = Hash(refresh),
                ExpiresAt = now + RefreshTokenLifetime,
                CreatedAt = TruncateToSecond(now),
            };
            next.Families.Add(family);
            var access = AddAccessToken(next, family, now);
            await CommitAsync(next, cancellationToken).ConfigureAwait(false);
            return new OAuthTokens(client.ToClient(), family.Id, access, refresh, AccessTokenLifetime);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Rotates <paramref name="refreshToken"/>: on success the old one is dead and a new pair is
    /// returned. A rotated token presented again revokes its family (<see cref="OAuthRefreshStatus.Reused"/>),
    /// except in the grace period below.
    /// </summary>
    /// <remarks>
    /// <para><b>Grace period.</b> A client whose refresh response was lost (a network drop) still
    /// holds the token it just rotated. That token, the family's immediately previous one, is
    /// accepted once more if it comes back within <see cref="RefreshGracePeriod"/> of its rotation
    /// and the newer refresh token has not been used: a new pair is issued, and the unused newer
    /// refresh token and the access tokens issued with it die (presenting that one later is reuse).
    /// Every other rotated token, a second use of the predecessor, one after the grace period,
    /// after the newer token was used, or from another client or for another resource, revokes the
    /// family as before.</para>
    /// </remarks>
    /// <param name="refreshToken">The refresh token as presented.</param>
    /// <param name="clientId">The authenticated client; must be the one the grant was issued to.</param>
    /// <param name="resource">The requested resource, or null for the grant's own.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<OAuthRefreshResult> RefreshAsync(string? refreshToken, string clientId, string? resource, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        if (string.IsNullOrEmpty(refreshToken) || refreshToken.Length > MaxSecretLength || string.IsNullOrEmpty(clientId))
        {
            return OAuthRefreshResult.Invalid;
        }

        string? canonical = null;
        if (resource is not null && (canonical = OAuthResource.Canonical(resource)) is null)
        {
            return OAuthRefreshResult.Invalid;
        }

        var hash = Hash(refreshToken);
        OAuthRefreshResult result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = Clone(await LoadAsync(cancellationToken).ConfigureAwait(false));
            var now = _time.GetUtcNow();
            StoredFamily? current = null;
            StoredFamily? rotated = null;
            var rotatedIndex = -1;
            foreach (var family in next.Families)
            {
                // No early exit: every stored hash is compared.
                if (CryptographicOperations.FixedTimeEquals(family.Hash, hash))
                {
                    current = family;
                }

                for (var i = 0; i < family.Rotated.Count; i++)
                {
                    if (CryptographicOperations.FixedTimeEquals(family.Rotated[i].Hash, hash))
                    {
                        rotated = family;
                        rotatedIndex = i;
                    }
                }
            }

            if (rotated is not null)
            {
                if (InGrace(next, rotated, rotatedIndex, clientId, canonical, now) is { } graceClient)
                {
                    var retried = RotateInGrace(next, rotated, graceClient, now);
                    Prune(next);
                    await CommitAsync(next, cancellationToken).ConfigureAwait(false);
                    return new OAuthRefreshResult(OAuthRefreshStatus.Issued, retried) { Retried = true };
                }

                RemoveFamily(next, rotated.Id);
                Prune(next);
                await CommitAsync(next, cancellationToken).ConfigureAwait(false);
                result = OAuthRefreshResult.Reused;
            }
            else
            {
                var client = current is null ? null : next.Clients.Find(c => c.Id == current.PrincipalId);
                if (current is null
                    || client is null
                    || current.ExpiresAt <= now
                    || !string.Equals(client.ClientId, clientId, StringComparison.Ordinal)
                    || (canonical is not null && !string.Equals(canonical, current.Resource, StringComparison.Ordinal)))
                {
                    return OAuthRefreshResult.Invalid;
                }

                foreach (var old in current.Rotated)
                {
                    // The newer token is in use: no rotated one is a retry any more.
                    old.GraceUntil = null;
                }

                current.Rotated.Insert(0, new StoredRotated { Hash = current.Hash, ExpiresAt = current.ExpiresAt, GraceUntil = now + RefreshGracePeriod });
                var tokens = NewPair(next, current, client, now);
                Prune(next);
                await CommitAsync(next, cancellationToken).ConfigureAwait(false);
                return new OAuthRefreshResult(OAuthRefreshStatus.Issued, tokens);
            }
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>
    /// The approved client <paramref name="accessToken"/> belongs to, or null when it is unknown,
    /// expired, revoked or for another resource. Records the use (to the minute).
    /// </summary>
    public async Task<OAuthClient?> ValidateAccessTokenAsync(string? accessToken, string resource, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        if (string.IsNullOrEmpty(accessToken) || accessToken.Length > MaxSecretLength || OAuthResource.Canonical(resource) is not { } canonical)
        {
            return null;
        }

        var hash = Hash(accessToken);
        var saved = false;
        OAuthClient result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
            StoredAccessToken? match = null;
            foreach (var token in state.AccessTokens)
            {
                // No early exit: every stored hash is compared.
                if (CryptographicOperations.FixedTimeEquals(token.Hash, hash))
                {
                    match = token;
                }
            }

            var now = _time.GetUtcNow();
            var client = match is null ? null : state.Clients.Find(c => c.Id == match.PrincipalId);
            if (match is null
                || client is null
                || match.ExpiresAt <= now
                || !string.Equals(match.Resource, canonical, StringComparison.Ordinal)
                || !state.Families.Exists(f => f.Id == match.FamilyId))
            {
                return null;
            }

            var minute = TruncateToMinute(now);
            if (client.LastUsedAt is not { } last || minute - last >= TimeSpan.FromMinutes(1))
            {
                var next = Clone(state);
                next.Clients.Find(c => c.Id == client.Id)!.LastUsedAt = minute;
                try
                {
                    await CommitAsync(next, cancellationToken).ConfigureAwait(false);
                    saved = true;
                    client = next.Clients.Find(c => c.Id == client.Id)!;
                }
                catch (LocalMcpException)
                {
                    // Not being able to record the time must not refuse a valid token.
                }
            }

            result = client.ToClient();
        }
        finally
        {
            _gate.Release();
        }

        if (saved)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    /// <summary>Ends one grant: its refresh token and access tokens stop working. The client stays approved. Unknown ids are ignored.</summary>
    public async Task RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!state.Families.Exists(f => f.Id == familyId))
            {
                return;
            }

            var next = Clone(state);
            RemoveFamily(next, familyId);
            Prune(next);
            await CommitAsync(next, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    /// <remarks>Also removes the client's policy and, for a registered client no other approval uses, its registration (and secret).</remarks>
    public async Task RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var client = state.Clients.Find(c => c.Id == id);
            if (client is null)
            {
                return;
            }

            var next = Clone(state);
            next.Clients.RemoveAll(c => c.Id == id);
            foreach (var family in next.Families.Where(f => f.PrincipalId == id).ToList())
            {
                RemoveFamily(next, family.Id);
            }

            next.AccessTokens.RemoveAll(t => t.PrincipalId == id);
            if (!next.Clients.Exists(c => string.Equals(c.ClientId, client.ClientId, StringComparison.Ordinal)))
            {
                next.Registrations.RemoveAll(r => string.Equals(r.ClientId, client.ClientId, StringComparison.Ordinal));
            }

            Prune(next);
            await CommitAsync(next, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (_policies is not null)
        {
            await _policies.RemoveAsync(id, cancellationToken).ConfigureAwait(false);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _gate.Dispose();

    internal static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// The client a rotated token may be retried for (the grace period of <see cref="RefreshAsync"/>),
    /// or null when presenting it is reuse.
    /// </summary>
    private static StoredClient? InGrace(GrantsFileDto state, StoredFamily family, int rotatedIndex, string clientId, string? canonical, DateTimeOffset now)
    {
        var client = state.Clients.Find(c => c.Id == family.PrincipalId);
        return rotatedIndex == 0
            && family.Rotated[0].GraceUntil is { } until
            && now < until
            && family.Rotated[0].ExpiresAt > now
            && family.ExpiresAt > now
            && client is not null
            && string.Equals(client.ClientId, clientId, StringComparison.Ordinal)
            && (canonical is null || string.Equals(canonical, family.Resource, StringComparison.Ordinal))
                ? client
                : null;
    }

    /// <summary>
    /// The retry of the grace period: the predecessor's one chance is used, the unused newer
    /// refresh token becomes a rotated one without grace (presenting it later is reuse), the access
    /// tokens issued with it die, and a new pair is issued.
    /// </summary>
    private static OAuthTokens RotateInGrace(GrantsFileDto state, StoredFamily family, StoredClient client, DateTimeOffset now)
    {
        family.Rotated[0].GraceUntil = null;
        var unused = family.Hash;
        state.AccessTokens.RemoveAll(t => t.FamilyId == family.Id && t.RefreshHash is { } paired && CryptographicOperations.FixedTimeEquals(paired, unused));
        family.Rotated.Insert(0, new StoredRotated { Hash = unused, ExpiresAt = family.ExpiresAt });
        return NewPair(state, family, client, now);
    }

    /// <summary>Gives <paramref name="family"/> a new refresh token and an access token paired with it.</summary>
    private static OAuthTokens NewPair(GrantsFileDto state, StoredFamily family, StoredClient client, DateTimeOffset now)
    {
        if (family.Rotated.Count > MaxRotatedPerFamily)
        {
            family.Rotated.RemoveRange(MaxRotatedPerFamily, family.Rotated.Count - MaxRotatedPerFamily);
        }

        var refresh = RefreshTokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(SecretBytes));
        family.Hash = Hash(refresh);
        family.ExpiresAt = now + RefreshTokenLifetime;
        var access = AddAccessToken(state, family, now);
        return new OAuthTokens(client.ToClient(), family.Id, access, refresh, AccessTokenLifetime);
    }

    private static string AddAccessToken(GrantsFileDto state, StoredFamily family, DateTimeOffset now)
    {
        var value = AccessTokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(SecretBytes));
        state.AccessTokens.Add(new StoredAccessToken
        {
            Hash = Hash(value),
            PrincipalId = family.PrincipalId,
            FamilyId = family.Id,
            Resource = family.Resource,
            RefreshHash = family.Hash,
            ExpiresAt = now + AccessTokenLifetime,
        });

        var ofFamily = state.AccessTokens.Where(t => t.FamilyId == family.Id).OrderByDescending(t => t.ExpiresAt).ToList();
        foreach (var old in ofFamily.Skip(MaxAccessTokensPerFamily))
        {
            state.AccessTokens.Remove(old);
        }

        return value;
    }

    private static void RemoveFamily(GrantsFileDto state, Guid familyId)
    {
        state.Families.RemoveAll(f => f.Id == familyId);
        state.AccessTokens.RemoveAll(t => t.FamilyId == familyId);
    }

    private static bool IsUsed(GrantsFileDto state, string clientId) =>
        state.Clients.Exists(c => string.Equals(c.ClientId, clientId, StringComparison.Ordinal));

    private static bool IsExpiredPending(GrantsFileDto state, StoredRegistration registration, DateTimeOffset now) =>
        !IsUsed(state, registration.ClientId) && registration.RegisteredAt + PendingRegistrationLifetime <= now;

    /// <summary>Drops what has expired: access tokens, families, rotated hashes, unapproved registrations.</summary>
    private void Prune(GrantsFileDto state)
    {
        var now = _time.GetUtcNow();
        state.AccessTokens.RemoveAll(t => t.ExpiresAt <= now || !state.Clients.Exists(c => c.Id == t.PrincipalId));
        foreach (var family in state.Families)
        {
            family.Rotated.RemoveAll(r => r.ExpiresAt <= now);
        }

        var deadFamilies = state.Families
            .Where(f => (f.ExpiresAt <= now && f.Rotated.Count == 0) || !state.Clients.Exists(c => c.Id == f.PrincipalId))
            .Select(f => f.Id)
            .ToList();
        foreach (var id in deadFamilies)
        {
            RemoveFamily(state, id);
        }

        state.Registrations.RemoveAll(r => IsExpiredPending(state, r, now));
    }

    private static GrantsFileDto Clone(GrantsFileDto state) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(state, OAuthGrantsJsonContext.Default.GrantsFileDto), OAuthGrantsJsonContext.Default.GrantsFileDto)!;

    private static DateTimeOffset TruncateToSecond(DateTimeOffset t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Offset);

    private static DateTimeOffset TruncateToMinute(DateTimeOffset t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerMinute), t.Offset);

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("OAuth grants use Windows DPAPI and are available only on Windows.");
        }
    }

    /// <summary>Writes <paramref name="next"/> and makes it current. Caller holds the gate.</summary>
    private async Task CommitAsync(GrantsFileDto next, CancellationToken cancellationToken)
    {
        await WriteAsync(next, cancellationToken).ConfigureAwait(false);
        _state = next;
    }

    /// <summary>The in-memory state, read on first use. Caller holds the gate.</summary>
    private async Task<GrantsFileDto> LoadAsync(CancellationToken cancellationToken)
    {
        if (_state is not null)
        {
            return _state;
        }

        if (!File.Exists(FilePath))
        {
            return _state = new GrantsFileDto { SchemaVersion = GrantsFileDto.CurrentSchemaVersion };
        }

        byte[] payload;
        try
        {
            payload = await File.ReadAllBytesAsync(FilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unusable("could not be opened", ex);
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var json = Unprotect(payload);
        GrantsFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize(json, OAuthGrantsJsonContext.Default.GrantsFileDto);
        }
        catch (JsonException)
        {
            throw Unusable("is not valid", null);
        }

        if (file is null || file.SchemaVersion <= 0)
        {
            throw Unusable("is not valid", null);
        }

        if (file.SchemaVersion > GrantsFileDto.CurrentSchemaVersion)
        {
            throw Unusable($"was written by a newer version of local-mcp (schema version {file.SchemaVersion})", null);
        }

        if (file.Clients is null || file.Registrations is null || file.Families is null || file.AccessTokens is null
            || file.Families.Exists(f => f?.Rotated is null))
        {
            throw Unusable("is not valid", null);
        }

        if (file.Clients.Exists(c => c is null || ClientTokenLabels.Check(c.Label) is not null)
            || file.Registrations.Exists(r => r is null || (r.SecretHash is not null && r.SecretHash.Length != 32))
            || file.Families.Exists(f => f is null || f.Hash is not { Length: 32 } || f.Rotated.Exists(r => r is null || r.Hash is not { Length: 32 }))
            || file.AccessTokens.Exists(t => t is null || t.Hash is not { Length: 32 } || (t.RefreshHash is not null && t.RefreshHash.Length != 32)))
        {
            throw Unusable("holds an invalid entry", null);
        }

        return _state = file;
    }

    private async Task WriteAsync(GrantsFileDto state, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        state.SchemaVersion = GrantsFileDto.CurrentSchemaVersion;
        var json = JsonSerializer.SerializeToUtf8Bytes(state, OAuthGrantsJsonContext.Default.GrantsFileDto);
        var payload = Protect(json);
        try
        {
            await AtomicFile.WriteAllBytesAsync(FilePath, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"The OAuth grants file '{FilePath}' could not be saved: {ex.Message}", ex);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(byte[] plain)
    {
        var blob = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        var payload = new byte[blob.Length + 1];
        payload[0] = FormatVersion;
        blob.CopyTo(payload, 1);
        return payload;
    }

    [SupportedOSPlatform("windows")]
    private byte[] Unprotect(byte[] payload)
    {
        if (payload.Length < 2 || payload[0] != FormatVersion)
        {
            throw Unusable("is not an OAuth grants file of this version", null);
        }

        try
        {
            return ProtectedData.Unprotect(payload.AsSpan(1).ToArray(), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw Unusable("cannot be decrypted (it may come from another Windows user or computer)", ex);
        }
    }

    private LocalMcpException Unusable(string reason, Exception? inner) => new(
        ErrorCode.Internal,
        $"The OAuth grants file '{FilePath}' {reason}. It has been left unchanged and OAuth clients are refused; move it away and connect the clients again.",
        inner);
}

#pragma warning disable CA1819, CA2227 // DTOs for JSON; arrays and lists are never handed out.

/// <summary>An approved client. Never a secret.</summary>
internal sealed class StoredClient
{
    public Guid Id { get; set; }

    public string Label { get; set; } = string.Empty;

    public string ClientName { get; set; } = string.Empty;

    /// <summary>The OAuth client id: a metadata document URL or a registered id.</summary>
    public string ClientId { get; set; } = string.Empty;

    public string RedirectUri { get; set; } = string.Empty;

    public string RedirectHost { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public OAuthClient ToClient() => new(Id, Label, ClientName, RedirectHost, CreatedAt, LastUsedAt);

    public override string ToString() => $"{Label} ({Id})";
}

/// <summary>A dynamic client registration: the secret only as a hash.</summary>
internal sealed class StoredRegistration
{
    public string ClientId { get; set; } = string.Empty;

    public string ClientName { get; set; } = string.Empty;

    public List<string> RedirectUris { get; set; } = [];

    public OAuthClientAuthMethod AuthMethod { get; set; }

    /// <summary>SHA-256 of the client secret, or null for a public client.</summary>
    public byte[]? SecretHash { get; set; }

    public DateTimeOffset RegisteredAt { get; set; }

    public OAuthRegistration ToRegistration() => new(ClientId, ClientName, RedirectUris.ToList(), AuthMethod, RegisteredAt);

    public override string ToString() => ClientId;
}

/// <summary>A grant: the current refresh token's hash and those it replaced.</summary>
internal sealed class StoredFamily
{
    public Guid Id { get; set; }

    public Guid PrincipalId { get; set; }

    /// <summary>Canonical resource (<see cref="OAuthResource"/>).</summary>
    public string Resource { get; set; } = string.Empty;

    /// <summary>SHA-256 of the current refresh token.</summary>
    public byte[] Hash { get; set; } = [];

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Refresh tokens already rotated, newest first; presenting one revokes the family.</summary>
    public List<StoredRotated> Rotated { get; set; } = [];

    public override string ToString() => Id.ToString();
}

internal sealed class StoredRotated
{
    public byte[] Hash { get; set; } = [];

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// Until when this token may still be presented once (the grace period of
    /// <see cref="OAuthGrantStore.RefreshAsync"/>); null when it may not: older files, a token
    /// whose successor was used, a predecessor already retried, an unused token killed by a retry.
    /// </summary>
    public DateTimeOffset? GraceUntil { get; set; }

    public override string ToString() => "rotated refresh token";
}

internal sealed class StoredAccessToken
{
    /// <summary>SHA-256 of the access token.</summary>
    public byte[] Hash { get; set; } = [];

    public Guid PrincipalId { get; set; }

    public Guid FamilyId { get; set; }

    public string Resource { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 of the refresh token issued in the same response, so a grace-period retry can end
    /// the access tokens of the refresh token it kills. Null in older files.
    /// </summary>
    public byte[]? RefreshHash { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public override string ToString() => $"access token of {PrincipalId}";
}

internal sealed class GrantsFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public List<StoredClient> Clients { get; set; } = [];

    public List<StoredRegistration> Registrations { get; set; } = [];

    public List<StoredFamily> Families { get; set; } = [];

    public List<StoredAccessToken> AccessTokens { get; set; } = [];
}

#pragma warning restore CA1819, CA2227

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(GrantsFileDto))]
internal sealed partial class OAuthGrantsJsonContext : JsonSerializerContext;
