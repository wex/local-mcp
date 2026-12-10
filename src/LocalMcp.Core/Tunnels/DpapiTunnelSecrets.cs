using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// <see cref="ITunnelSecrets"/> on Windows DPAPI, current-user scope, like the profile
/// passwords: one file per secret in <c>secrets\</c> under
/// <see cref="AppPaths.SettingsDirectory"/> (<c>tunnel-ngrok.secret</c>,
/// <c>tunnel-cloudflare.secret</c>), a format byte and the DPAPI blob with app-specific
/// entropy. Values never appear in messages or <see cref="object.ToString"/>.
/// </summary>
internal sealed class DpapiTunnelSecrets : ITunnelSecrets, IDisposable
{
    private const byte FormatVersion = 1;

    /// <summary>Its own entropy, so a profile secret blob cannot be swapped in for a tunnel one.</summary>
    private static readonly byte[] Entropy = "local-mcp/tunnel-secrets/v1"u8.ToArray();

    private readonly SemaphoreSlim _gate = new(1, 1);

    public DpapiTunnelSecrets(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        SecretsDirectory = Path.Combine(paths.SettingsDirectory, DpapiSecretStore.DirectoryName);
    }

    public event EventHandler? Changed;

    public string SecretsDirectory { get; }

    public string PathFor(TunnelSecretKind kind) => Path.Combine(SecretsDirectory, kind switch
    {
        TunnelSecretKind.NgrokAuthtoken => "tunnel-ngrok.secret",
        TunnelSecretKind.CloudflareRunToken => "tunnel-cloudflare.secret",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    });

    public Task<bool> HasAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        return Task.FromResult(File.Exists(PathFor(kind)));
    }

    public async Task<string?> GetAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        var path = PathFor(kind);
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
            throw CoreText.Error(ErrorCode.Internal, ex, "TunnelSecret.NotRead", Describe(kind), ex.Message);
        }
        finally
        {
            _gate.Release();
        }

        return Unprotect(kind, payload);
    }

    public async Task SetAsync(TunnelSecretKind kind, string value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw CoreText.Error(ErrorCode.Usage, "TunnelSecret.PasteFirst", Describe(kind));
        }

        if (trimmed.Any(char.IsControl) || trimmed.Length > 4096)
        {
            throw CoreText.Error(ErrorCode.Usage, "TunnelSecret.LineBreaks", Describe(kind));
        }

        var payload = Protect(trimmed);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AtomicFile.WriteAllBytesAsync(PathFor(kind), payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Internal, ex, "TunnelSecret.NotSaved", Describe(kind), ex.Message);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveAsync(TunnelSecretKind kind, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw NotSupported();
        }

        var removed = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = PathFor(kind);
            if (File.Exists(path))
            {
                File.Delete(path);
                removed = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Internal, ex, "TunnelSecret.NotRemoved", Describe(kind), ex.Message);
        }
        finally
        {
            _gate.Release();
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose() => _gate.Dispose();

    public override string ToString() => $"{nameof(DpapiTunnelSecrets)} ({SecretsDirectory})";

    internal static string Describe(TunnelSecretKind kind) => kind switch
    {
        TunnelSecretKind.NgrokAuthtoken => CoreText.Message("TunnelSecret.Ngrok"),
        TunnelSecretKind.CloudflareRunToken => CoreText.Message("TunnelSecret.Cloudflare"),
        _ => CoreText.Message("TunnelSecret.Other"),
    };

    private static PlatformNotSupportedException NotSupported() =>
        new("Tunnel tokens use Windows DPAPI and are available only on Windows.");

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
    private static string Unprotect(TunnelSecretKind kind, byte[] payload)
    {
        if (payload.Length < 2 || payload[0] != FormatVersion)
        {
            throw CannotDecrypt(kind, null);
        }

        byte[] plain;
        try
        {
            plain = ProtectedData.Unprotect(payload.AsSpan(1).ToArray(), Entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            throw CannotDecrypt(kind, ex);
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

    private static LocalMcpException CannotDecrypt(TunnelSecretKind kind, Exception? inner) =>
        CoreText.Error(ErrorCode.ConnectionFailed, inner, "TunnelSecret.CannotDecrypt", Describe(kind));
}
