namespace LocalMcp.Core.Contracts;

/// <summary>
/// Persistent profile storage under %AppData%\local-mcp (SPEC 8.1). Implemented in
/// Core/Profiles (WP 1E). Only the app's UI writes; tools only read.
/// </summary>
/// <remarks>
/// When the profiles file exists but cannot be used (unreadable, invalid, from a newer
/// version), it is never overwritten: every member throws <see cref="LocalMcpException"/>
/// with <see cref="ErrorCode.Internal"/> and a message naming the file and the reason, which
/// the app shows to the user.
/// </remarks>
public interface IProfileStore
{
    Task<IReadOnlyList<Profile>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Finds a profile by name, case-insensitively. Disabled profiles are returned too.</summary>
    Task<Profile?> FindAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or updates by <see cref="Profile.Id"/>. Throws <see cref="LocalMcpException"/>
    /// with <see cref="ErrorCode.Usage"/> on an invalid or duplicate name, or a connection
    /// string that contains a password.
    /// </summary>
    Task SaveAsync(Profile profile, CancellationToken cancellationToken = default);

    /// <summary>Removes the profile. Does not touch the secret; callers remove it separately.</summary>
    Task RemoveAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Raised after any successful save or remove.</summary>
    event EventHandler? Changed;
}

/// <summary>Which secret of a profile.</summary>
public enum SecretKind
{
    /// <summary>The database password.</summary>
    Password,

    /// <summary>The password of an encrypted client certificate key (Npgsql <c>SSL Password</c>, MySqlConnector <c>CertificatePassword</c>).</summary>
    ClientKeyPassword,
}

/// <summary>
/// Secret storage, DPAPI current-user scope on Windows (SPEC 8.2). Implemented in
/// Core/Profiles (WP 1E). A secret never appears in arguments, results, the activity log,
/// error messages or <c>ToString()</c> output. Each profile has one secret per
/// <see cref="SecretKind"/>.
/// </summary>
/// <remarks>Every member throws <see cref="PlatformNotSupportedException"/> off Windows.</remarks>
public interface ISecretStore
{
    Task SetAsync(Guid profileId, string secret, CancellationToken cancellationToken = default) =>
        SetAsync(profileId, SecretKind.Password, secret, cancellationToken);

    Task SetAsync(Guid profileId, SecretKind kind, string secret, CancellationToken cancellationToken = default);

    Task<string?> GetAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default);

    /// <summary>Removes one secret of the profile.</summary>
    Task RemoveAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns null when no secret is stored. Throws <see cref="LocalMcpException"/> with
    /// <see cref="ErrorCode.ConnectionFailed"/> when the stored secret cannot be decrypted
    /// (another user or machine); the user has to enter it again.
    /// </summary>
    Task<string?> GetAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        GetAsync(profileId, SecretKind.Password, cancellationToken);

    /// <summary>Removes every secret of the profile.</summary>
    Task RemoveAsync(Guid profileId, CancellationToken cancellationToken = default);

    /// <summary>Every secret of the profile, for opening a connection.</summary>
    async Task<ProfileSecrets> GetAllAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        new(
            await GetAsync(profileId, SecretKind.Password, cancellationToken).ConfigureAwait(false),
            await GetAsync(profileId, SecretKind.ClientKeyPassword, cancellationToken).ConfigureAwait(false));
}
