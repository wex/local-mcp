using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Tunnels;

/// <summary>
/// <see cref="ITunnelSettings"/> on a JSON file, <c>tunnel.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/>. Behaves like the remote access settings: a missing
/// file means the defaults (manual); a file that cannot be read, does not parse, comes from a
/// newer schema version or holds invalid values is never overwritten, <see cref="Current"/>
/// falls back to the defaults (so no agent runs) and <see cref="Problem"/> says why.
/// </summary>
internal sealed class JsonTunnelSettings : ITunnelSettings, IDisposable
{
    public const string FileName = "tunnel.json";

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private TunnelOptions? _current;
    private string? _problem;

    public JsonTunnelSettings(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public TunnelOptions Current
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _current!;
            }
        }
    }

    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _problem is null
                    ? null
                    : $"The tunnel settings file '{FilePath}' {_problem}, so the app runs no tunnel. The file is left unchanged; fix or move it, then save again.";
            }
        }
    }

    public async Task SaveAsync(TunnelOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Check() is { Count: > 0 } errors)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
        }

        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                Reload();
                if (_problem is not null)
                {
                    throw new LocalMcpException(
                        ErrorCode.Internal,
                        $"The tunnel settings file '{FilePath}' {_problem}. It has been left unchanged; fix or move it, then save again.");
                }
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(TunnelSettingsDto.From(options), TunnelJsonContext.Default.TunnelSettingsDto);
            try
            {
                await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Internal, $"The tunnel settings file '{FilePath}' could not be saved: {ex.Message}", ex);
            }

            lock (_lock)
            {
                _current = options;
                _problem = null;
            }
        }
        finally
        {
            _saveGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => _saveGate.Dispose();

    private void EnsureLoaded()
    {
        if (_current is null)
        {
            Reload();
        }
    }

    private void Reload()
    {
        var defaults = new TunnelOptions();
        if (!File.Exists(FilePath))
        {
            (_current, _problem) = (defaults, null);
            return;
        }

        try
        {
            (_current, _problem) = (Read(), null);
        }
        catch (UnusableFileException ex)
        {
            (_current, _problem) = (defaults, ex.Message);
        }
    }

    private TunnelOptions Read()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnusableFileException($"could not be opened ({ex.Message})");
        }

        TunnelSettingsDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, TunnelJsonContext.Default.TunnelSettingsDto);
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" (line {line + 1})" : string.Empty;
            throw new UnusableFileException($"is not valid JSON{where}");
        }

        if (dto is null)
        {
            throw new UnusableFileException("is empty");
        }

        if (dto.SchemaVersion <= 0)
        {
            throw new UnusableFileException("has no schemaVersion");
        }

        if (dto.SchemaVersion > TunnelSettingsDto.CurrentSchemaVersion)
        {
            throw new UnusableFileException(
                $"was written by a newer version of local-mcp (schema version {dto.SchemaVersion}, this version reads {TunnelSettingsDto.CurrentSchemaVersion})");
        }

        TunnelOptions options;
        try
        {
            options = dto.ToOptions();
        }
        catch (ArgumentException)
        {
            throw new UnusableFileException("names an unknown tunnel provider");
        }

        if (options.Check() is { Count: > 0 } errors)
        {
            throw new UnusableFileException($"holds invalid values: {string.Join(" ", errors)}");
        }

        return options;
    }

#pragma warning disable CA1032, CA1064 // Private control-flow exception, never leaves this class.
    private sealed class UnusableFileException(string message) : Exception(message);
#pragma warning restore CA1032, CA1064
}

/// <summary>On-disk shape of <c>tunnel.json</c>. Missing values take the defaults.</summary>
internal sealed class TunnelSettingsDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public string? Provider { get; set; }

    public bool? StartWithRemoteAccess { get; set; }

    public string? NgrokPath { get; set; }

    public string? NgrokDomain { get; set; }

    public string? CloudflaredPath { get; set; }

    public CloudflareDto? Cloudflare { get; set; }

    public static TunnelSettingsDto From(TunnelOptions options) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Provider = options.Provider.ToString(),
        StartWithRemoteAccess = options.StartWithRemoteAccess,
        NgrokPath = options.NgrokPath,
        NgrokDomain = options.NgrokDomain,
        CloudflaredPath = options.CloudflaredPath,
        Cloudflare = options.Cloudflare is { } cf
            ? new CloudflareDto { AccountId = cf.AccountId, ZoneId = cf.ZoneId, Hostname = cf.Hostname, TunnelId = cf.TunnelId, TunnelName = cf.TunnelName, Port = cf.Port }
            : null,
    };

    /// <summary>The options; throws <see cref="ArgumentException"/> on an unknown provider name.</summary>
    public TunnelOptions ToOptions()
    {
        var defaults = new TunnelOptions();
        var provider = string.IsNullOrWhiteSpace(Provider)
            ? defaults.Provider
            : Enum.TryParse<TunnelProvider>(Provider, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(Provider, out _)
                ? parsed
                : throw new ArgumentException("Unknown provider.", nameof(Provider));
        return defaults with
        {
            Provider = provider,
            StartWithRemoteAccess = StartWithRemoteAccess ?? defaults.StartWithRemoteAccess,
            NgrokPath = Blank(NgrokPath),
            NgrokDomain = Blank(NgrokDomain),
            CloudflaredPath = Blank(CloudflaredPath),
            Cloudflare = Cloudflare is { } cf
                ? new CloudflareTunnelConfig(cf.AccountId ?? string.Empty, cf.ZoneId ?? string.Empty, cf.Hostname ?? string.Empty, cf.TunnelId ?? string.Empty, cf.TunnelName ?? string.Empty, cf.Port ?? 0)
                : null,
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal sealed class CloudflareDto
    {
        public string? AccountId { get; set; }

        public string? ZoneId { get; set; }

        public string? Hostname { get; set; }

        public string? TunnelId { get; set; }

        public string? TunnelName { get; set; }

        public int? Port { get; set; }
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TunnelSettingsDto))]
internal sealed partial class TunnelJsonContext : JsonSerializerContext;
