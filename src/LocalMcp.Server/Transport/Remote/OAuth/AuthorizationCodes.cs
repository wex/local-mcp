using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Clients.OAuth;

namespace LocalMcp.Server.Transport.Remote.OAuth;

/// <summary>What an authorization code stands for. Bound to the client, redirect URI, PKCE challenge and resource.</summary>
internal sealed class CodeGrant
{
    public required Guid PrincipalId { get; init; }

    public required string ClientId { get; init; }

    public required string RedirectUri { get; init; }

    /// <summary>The S256 code challenge (base64url of SHA-256 of the verifier).</summary>
    public required string CodeChallenge { get; init; }

    /// <summary>Canonical resource (<see cref="OAuthResource"/>).</summary>
    public required string Resource { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>The grant the code was exchanged for, so a replayed code can revoke it.</summary>
    public Guid? FamilyId { get; set; }

    public override string ToString() => $"code for {PrincipalId}";
}

internal enum CodeRedemption
{
    /// <summary>First presentation of a live code.</summary>
    Redeemed,

    /// <summary>Unknown or expired.</summary>
    Invalid,

    /// <summary>Presented before: the grant issued for it must be revoked.</summary>
    Replayed,
}

/// <summary>
/// Authorization codes, in memory only: 32 random bytes, kept as SHA-256 hashes, single use,
/// short-lived. A code is spent on its first presentation whatever the outcome; a second
/// presentation reports <see cref="CodeRedemption.Replayed"/> (OAuth 2.1, 4.1.3).
/// </summary>
internal sealed class AuthorizationCodes
{
    /// <summary>Spent codes are remembered this long after they expire, to recognise replays.</summary>
    private static readonly TimeSpan ReplayMemory = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly List<Entry> _entries = [];

    public AuthorizationCodes(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>Issues a code for <paramref name="grant"/>; the value is returned once.</summary>
    public string Issue(CodeGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var code = OAuthRandom.Token(32);
        lock (_gate)
        {
            Prune();
            _entries.Add(new Entry(SHA256.HashData(Encoding.UTF8.GetBytes(code)), grant));
        }

        return code;
    }

    /// <summary>Spends <paramref name="code"/>. The grant is returned for <see cref="CodeRedemption.Redeemed"/> and <see cref="CodeRedemption.Replayed"/>.</summary>
    public (CodeRedemption Result, CodeGrant? Grant) Redeem(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 128)
        {
            return (CodeRedemption.Invalid, null);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        lock (_gate)
        {
            Prune();
            Entry? match = null;
            foreach (var entry in _entries)
            {
                // No early exit: every stored hash is compared.
                if (CryptographicOperations.FixedTimeEquals(entry.Hash, hash))
                {
                    match = entry;
                }
            }

            if (match is null)
            {
                return (CodeRedemption.Invalid, null);
            }

            if (match.Spent)
            {
                return (CodeRedemption.Replayed, match.Grant);
            }

            match.Spent = true;
            return match.Grant.ExpiresAt <= _time.GetUtcNow() ? (CodeRedemption.Invalid, null) : (CodeRedemption.Redeemed, match.Grant);
        }
    }

    private void Prune()
    {
        var now = _time.GetUtcNow();
        _entries.RemoveAll(e => e.Grant.ExpiresAt + ReplayMemory <= now);
    }

    private sealed class Entry(byte[] hash, CodeGrant grant)
    {
        public byte[] Hash { get; } = hash;

        public CodeGrant Grant { get; } = grant;

        public bool Spent { get; set; }
    }
}
