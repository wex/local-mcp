using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Clients;

/// <summary>
/// <see cref="IClientTokenStore"/> on one file, <c>client-tokens.dat</c> in
/// <see cref="AppPaths.SettingsDirectory"/>: a format byte and a DPAPI blob (current user,
/// app-specific entropy) of a JSON list of tokens. The list holds each token's id, label,
/// times and the SHA-256 hash of its value; the value itself is never stored.
/// </summary>
/// <remarks>
/// <para>A token is <c>lmcp_</c> followed by 32 random bytes in base64url, so a plain hash is
/// enough (there is nothing to guess). Verification hashes the presented value and compares
/// it with every stored hash with <see cref="CryptographicOperations.FixedTimeEquals"/>,
/// without stopping at a match.</para>
/// <para>A file that cannot be read or decrypted is never overwritten: every member fails
/// with <see cref="ErrorCode.Internal"/> until the user moves it away (all HTTP requests
/// are refused meanwhile).</para>
/// <para>Last-used times are kept to the minute and written at most once a minute per
/// token.</para>
/// </remarks>
internal sealed class DpapiClientTokenStore : IClientTokenStore, IDisposable
{
    public const string FileName = "client-tokens.dat";

    /// <summary>Prefix of every token value, so a leaked token is recognisable (secret scanners).</summary>
    public const string TokenPrefix = "lmcp_";

    /// <summary>Longer presented values are refused without hashing.</summary>
    internal const int MaxTokenLength = 128;

    private const byte FormatVersion = 1;

    private const int TokenBytes = 32;

    private static readonly byte[] Entropy = "local-mcp/client-tokens/v1"u8.ToArray();

    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<StoredToken>? _tokens;

    public DpapiClientTokenStore(AppPaths paths, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(time);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
        _time = time;
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public async Task<IReadOnlyList<ClientToken>> ListAsync(CancellationToken cancellationToken = default)
    {
        RequireWindows();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(cancellationToken).ConfigureAwait(false)).Select(t => t.ToToken()).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<NewClientToken> CreateAsync(string label, CancellationToken cancellationToken = default) =>
        CreateAsync(label, ClientTokenKind.Local, cancellationToken);

    public async Task<NewClientToken> CreateAsync(string label, ClientTokenKind kind, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        if (ClientTokenLabels.Check(label) is { } problem)
        {
            throw new LocalMcpException(ErrorCode.Usage, problem);
        }

        var value = TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(TokenBytes));
        var stored = new StoredToken
        {
            Id = Guid.NewGuid(),
            Label = label,
            Kind = kind,
            CreatedAt = TruncateToSecond(_time.GetUtcNow()),
            Hash = Hash(value),
        };

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (current.Exists(t => string.Equals(t.Label, label, StringComparison.OrdinalIgnoreCase)))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"A token for '{label}' already exists. Revoke it first, or use another name.");
            }

            var next = current.Append(stored).ToList();
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _tokens = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return new NewClientToken(stored.ToToken(), value);
    }

    public async Task RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!current.Exists(t => t.Id == id))
            {
                return;
            }

            var next = current.Where(t => t.Id != id).ToList();
            await WriteAsync(next, cancellationToken).ConfigureAwait(false);
            _tokens = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<ClientToken?> VerifyAsync(string presented, CancellationToken cancellationToken = default)
    {
        RequireWindows();
        if (string.IsNullOrEmpty(presented) || presented.Length > MaxTokenLength)
        {
            return null;
        }

        var hash = Hash(presented);
        var saved = false;
        ClientToken? result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tokens = await LoadAsync(cancellationToken).ConfigureAwait(false);
            StoredToken? match = null;
            foreach (var token in tokens)
            {
                // No early exit: every stored hash is compared.
                if (CryptographicOperations.FixedTimeEquals(token.Hash, hash))
                {
                    match = token;
                }
            }

            if (match is null)
            {
                return null;
            }

            var now = TruncateToMinute(_time.GetUtcNow());
            if (match.LastUsedAt is not { } last || now - last >= TimeSpan.FromMinutes(1))
            {
                var updated = match with { LastUsedAt = now };
                var next = tokens.Select(t => t.Id == match.Id ? updated : t).ToList();
                try
                {
                    await WriteAsync(next, cancellationToken).ConfigureAwait(false);
                    saved = true;
                }
                catch (LocalMcpException)
                {
                    // Not being able to record the time must not refuse a valid token.
                }

                _tokens = next;
                match = updated;
            }

            result = match.ToToken();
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

    public void Dispose() => _gate.Dispose();

    internal static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static DateTimeOffset TruncateToSecond(DateTimeOffset t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Offset);

    private static DateTimeOffset TruncateToMinute(DateTimeOffset t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerMinute), t.Offset);

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Client tokens use Windows DPAPI and are available only on Windows.");
        }
    }

    /// <summary>The in-memory list, read on first use. Caller holds the gate.</summary>
    private async Task<List<StoredToken>> LoadAsync(CancellationToken cancellationToken)
    {
        if (_tokens is not null)
        {
            return _tokens;
        }

        if (!File.Exists(FilePath))
        {
            return _tokens = [];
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
        TokensFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize(json, ClientTokensJsonContext.Default.TokensFileDto);
        }
        catch (JsonException)
        {
            throw Unusable("is not valid", null);
        }

        if (file is null || file.SchemaVersion <= 0)
        {
            throw Unusable("is not valid", null);
        }

        if (file.SchemaVersion > TokensFileDto.CurrentSchemaVersion)
        {
            throw Unusable($"was written by a newer version of local-mcp (schema version {file.SchemaVersion})", null);
        }

        var tokens = new List<StoredToken>();
        foreach (var token in file.Tokens ?? [])
        {
            if (token is null || token.Hash is not { Length: 32 } || ClientTokenLabels.Check(token.Label) is not null || tokens.Exists(t => t.Id == token.Id))
            {
                throw Unusable("holds an invalid token entry", null);
            }

            tokens.Add(token);
        }

        return _tokens = tokens;
    }

    private async Task WriteAsync(List<StoredToken> tokens, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(
            new TokensFileDto { SchemaVersion = TokensFileDto.CurrentSchemaVersion, Tokens = tokens },
            ClientTokensJsonContext.Default.TokensFileDto);
        var payload = Protect(json);
        try
        {
            await AtomicFile.WriteAllBytesAsync(FilePath, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Internal, $"The client tokens file '{FilePath}' could not be saved: {ex.Message}", ex);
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
            throw Unusable("is not a client tokens file of this version", null);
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
        $"The client tokens file '{FilePath}' {reason}. It has been left unchanged and HTTP clients are refused; move it away and create new tokens.",
        inner);
}

/// <summary>One stored token: never the value, only its hash.</summary>
internal sealed record StoredToken
{
    public Guid Id { get; init; }

    public string Label { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>Absent in files written before Wave 5, which read as local.</summary>
    public ClientTokenKind Kind { get; init; }

    /// <summary>SHA-256 of the token value.</summary>
#pragma warning disable CA1819 // A DTO for JSON; the array is never handed out.
    public byte[] Hash { get; init; } = [];
#pragma warning restore CA1819

    public ClientToken ToToken() => new(Id, Label, CreatedAt, LastUsedAt, Kind);

    // The record's generated ToString would print the hash; it is not secret, but keep it out of logs anyway.
    public override string ToString() => $"{Label} ({Id})";
}

internal sealed class TokensFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

#pragma warning disable CA2227 // A DTO for JSON.
    public List<StoredToken>? Tokens { get; set; }
#pragma warning restore CA2227
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(TokensFileDto))]
internal sealed partial class ClientTokensJsonContext : JsonSerializerContext;
