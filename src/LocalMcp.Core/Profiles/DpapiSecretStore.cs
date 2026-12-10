using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Profiles;

/// <summary>
/// <see cref="ISecretStore"/> on Windows DPAPI, current-user scope (SPEC 8.2). Each secret is
/// one file under <see cref="AppPaths.SettingsDirectory"/>, holding a format byte and the
/// DPAPI blob: <c>secrets\&lt;profile id&gt;.secret</c> for the password and
/// <c>secrets\&lt;profile id&gt;.client-key.secret</c> for the client certificate key password.
/// </summary>
/// <remarks>
/// Every member throws <see cref="PlatformNotSupportedException"/> off Windows. Secrets
/// never appear in exception messages or <see cref="object.ToString"/>.
/// </remarks>
internal sealed class DpapiSecretStore : ISecretStore, IDisposable
{
    public const string DirectoryName = "secrets";

    private const byte FormatVersion = 1;

    /// <summary>
    /// Fixed, app-specific optional entropy: another program running as the same user cannot
    /// decrypt these blobs with a plain <c>CryptUnprotectData</c> call without knowing it.
    /// </summary>
    private static readonly byte[] Entropy = "local-mcp/secret-store/v1"u8.ToArray();

    private readonly SemaphoreSlim _gate = new(1, 1);

    public DpapiSecretStore(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        SecretsDirectory = Path.Combine(paths.SettingsDirectory, DirectoryName);
    }

    public string SecretsDirectory { get; }

    public string PathFor(Guid profileId) => PathFor(profileId, SecretKind.Password);

    /// <summary><c>&lt;id&gt;.secret</c> for the password (the original layout), <c>&lt;id&gt;.client-key.secret</c> for the client key password.</summary>
    public string PathFor(Guid profileId, SecretKind kind) => Path.Combine(
        SecretsDirectory,
        profileId.ToString("D") + kind switch
        {
            SecretKind.Password => ".secret",
            SecretKind.ClientKeyPassword => ".client-key.secret",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        });

    public Task SetAsync(Guid profileId, string secret, CancellationToken cancellationToken = default) =>
        SetAsync(profileId, SecretKind.Password, secret, cancellationToken);

    public Task<string?> GetAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        GetAsync(profileId, SecretKind.Password, cancellationToken);

    public async Task RemoveAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        foreach (var kind in Enum.GetValues<SecretKind>())
        {
            await RemoveAsync(profileId, kind, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetAsync(Guid profileId, SecretKind kind, string secret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        var payload = Protect(secret);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AtomicFile.WriteAllBytesAsync(PathFor(profileId, kind), payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"The {Describe(kind)} for profile {profileId} could not be saved: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        var path = PathFor(profileId, kind);
        byte[] payload;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            payload = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"The saved {Describe(kind)} for profile {profileId} could not be read: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }

        return Unprotect(profileId, kind, payload);
    }

    public async Task RemoveAsync(Guid profileId, SecretKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        var path = PathFor(profileId, kind);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"The saved {Describe(kind)} for profile {profileId} could not be removed: {ex.Message}", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private static PlatformNotSupportedException NotSupported() =>
        new("Saved passwords use Windows DPAPI and are available only on Windows.");

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var blob = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var payload = new byte[blob.Length + 1];
            payload[0] = FormatVersion;
            blob.CopyTo(payload, 1);
            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string Unprotect(Guid profileId, SecretKind kind, byte[] payload)
    {
        if (payload.Length < 2 || payload[0] != FormatVersion)
        {
            throw CannotDecrypt(profileId, kind, null);
        }

        byte[] plain;
        try
        {
            plain = ProtectedData.Unprotect(payload.AsSpan(1).ToArray(), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw CannotDecrypt(profileId, kind, ex);
        }

        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static LocalMcpException CannotDecrypt(Guid profileId, SecretKind kind, Exception? inner) => new(
        ErrorCode.ConnectionFailed,
        $"The saved {Describe(kind)} for profile {profileId} cannot be decrypted; it may have been saved by another Windows user or on another computer. Enter the {Describe(kind)} again in the app.",
        inner);

    /// <summary>What a secret is called in messages.</summary>
    private static string Describe(SecretKind kind) => kind switch
    {
        SecretKind.ClientKeyPassword => "client certificate key password",
        _ => "password",
    };
}
