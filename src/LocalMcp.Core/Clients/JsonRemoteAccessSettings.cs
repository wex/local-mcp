using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Clients;

/// <summary>
/// <see cref="IRemoteAccessSettings"/> on a JSON file, <c>remote-access.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> (decision 0001, 4.3).
/// </summary>
/// <remarks>
/// Behaves like <see cref="JsonHttpTransportSettings"/>: a missing file means the defaults
/// (remote access off); a file that cannot be read, does not parse, comes from a newer schema
/// version or holds invalid values is never overwritten, <see cref="Current"/> falls back to
/// the defaults (so remote access stays off) and <see cref="Problem"/> says why. Besides
/// <see cref="RemoteAccessOptions.Check"/>, each allowed Host rewrite must be a bare
/// <c>host</c> or <c>host:port</c>.
/// </remarks>
internal sealed class JsonRemoteAccessSettings : IRemoteAccessSettings, IDisposable
{
    public const string FileName = "remote-access.json";

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private RemoteAccessOptions? _current;
    private string? _problem;

    public JsonRemoteAccessSettings(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public RemoteAccessOptions Current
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
                    : $"The remote access settings file '{FilePath}' {_problem}, so remote access is off. The file is left unchanged; fix or move it, then save again.";
            }
        }
    }

    /// <summary>Every problem with <paramref name="options"/>: <see cref="RemoteAccessOptions.Check"/> plus the Host rewrite rules.</summary>
    public static IReadOnlyList<string> Validate(RemoteAccessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Check().ToList();
        if (options.AllowedHostRewrites is null)
        {
            errors.Add("The list of allowed Host values is missing.");
            return errors;
        }

        foreach (var entry in options.AllowedHostRewrites)
        {
            if (!IsHostValue(entry))
            {
                errors.Add($"'{Shorten(entry)}' is not a host name with an optional port, for example localhost:47822.");
            }
        }

        return errors;
    }

    public async Task SaveAsync(RemoteAccessOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = Validate(options);
        if (errors.Count > 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, string.Join(" ", errors));
        }

        // A copy, so a caller changing its list afterwards cannot change the stored settings.
        options = options with
        {
            AllowedHostRewrites = [.. options.AllowedHostRewrites.Select(h => h.Trim())],
            ExtraRedirectHosts = [.. options.ExtraRedirectHosts],
        };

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
                        $"The remote access settings file '{FilePath}' {_problem}. It has been left unchanged; fix or move it, then save again.");
                }
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(RemoteAccessSettingsDto.From(options), RemoteAccessJsonContext.Default.RemoteAccessSettingsDto);
            try
            {
                await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Internal, $"The remote access settings file '{FilePath}' could not be saved: {ex.Message}", ex);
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

    private static bool IsHostValue(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry) || entry.Length > 260)
        {
            return false;
        }

        entry = entry.Trim();
        if (entry.Contains("://", StringComparison.Ordinal) || entry.IndexOfAny(['/', '?', '#', '@', ' ']) >= 0)
        {
            return false;
        }

        return Uri.TryCreate($"http://{entry}/", UriKind.Absolute, out var uri)
            && uri.AbsolutePath == "/"
            && uri.UserInfo.Length == 0
            && uri.Host.Length > 0;
    }

    private static string Shorten(string? value) =>
        value is null ? string.Empty : value.Length <= 60 ? value : value[..60] + "...";

    private void EnsureLoaded()
    {
        if (_current is null)
        {
            Reload();
        }
    }

    private void Reload()
    {
        var defaults = new RemoteAccessOptions();
        if (!File.Exists(FilePath))
        {
            (_current, _problem) = (defaults, null);
            return;
        }

        try
        {
            (_current, _problem) = (Read(defaults), null);
        }
        catch (UnusableFileException ex)
        {
            (_current, _problem) = (defaults, ex.Message);
        }
    }

    private RemoteAccessOptions Read(RemoteAccessOptions defaults)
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

        RemoteAccessSettingsDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, RemoteAccessJsonContext.Default.RemoteAccessSettingsDto);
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

        if (dto.SchemaVersion > RemoteAccessSettingsDto.CurrentSchemaVersion)
        {
            throw new UnusableFileException(
                $"was written by a newer version of local-mcp (schema version {dto.SchemaVersion}, this version reads {RemoteAccessSettingsDto.CurrentSchemaVersion})");
        }

        var options = dto.ToOptions(defaults);
        var errors = Validate(options);
        if (errors.Count > 0)
        {
            throw new UnusableFileException($"holds invalid values: {string.Join(" ", errors)}");
        }

        return options;
    }

#pragma warning disable CA1032, CA1064 // Private control-flow exception, never leaves this class.
    private sealed class UnusableFileException(string message) : Exception(message);
#pragma warning restore CA1032, CA1064
}

/// <summary>On-disk shape of <c>remote-access.json</c>. Missing values take the defaults.</summary>
internal sealed class RemoteAccessSettingsDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public bool? Enabled { get; set; }

    public int? Port { get; set; }

    public string? PublicBaseUrl { get; set; }

#pragma warning disable CA2227 // A DTO for System.Text.Json.
    public List<string>? AllowedHostRewrites { get; set; }
#pragma warning restore CA2227

    public TimeSpan? IdleTimeout { get; set; }

    /// <summary>Failed credentials before the lock (PLAN 7e). Absent in files from before Wave 7: the default.</summary>
    public int? MaxFailedAuth { get; set; }

    /// <summary>Window the failures are counted in. Absent in older files: the default.</summary>
    public TimeSpan? FailedAuthWindow { get; set; }

    /// <summary>How long the lock lasts. Absent in older files: the default.</summary>
    public TimeSpan? LockDuration { get; set; }

#pragma warning disable CA2227 // A DTO for System.Text.Json.
    /// <summary>Extra OAuth redirect hosts (PLAN 7e). Absent in older files: none.</summary>
    public List<string>? ExtraRedirectHosts { get; set; }
#pragma warning restore CA2227

    public static RemoteAccessSettingsDto From(RemoteAccessOptions options) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Enabled = options.Enabled,
        Port = options.Port,
        PublicBaseUrl = options.PublicBaseUrl,
        AllowedHostRewrites = [.. options.AllowedHostRewrites],
        IdleTimeout = options.IdleTimeout,
        MaxFailedAuth = options.MaxFailedAuth,
        FailedAuthWindow = options.FailedAuthWindow,
        LockDuration = options.LockDuration,
        ExtraRedirectHosts = [.. options.ExtraRedirectHosts],
    };

    public RemoteAccessOptions ToOptions(RemoteAccessOptions defaults) => defaults with
    {
        Enabled = Enabled ?? defaults.Enabled,
        Port = Port ?? defaults.Port,
        PublicBaseUrl = string.IsNullOrWhiteSpace(PublicBaseUrl) ? defaults.PublicBaseUrl : PublicBaseUrl,
        AllowedHostRewrites = AllowedHostRewrites is null ? defaults.AllowedHostRewrites : [.. AllowedHostRewrites],
        IdleTimeout = IdleTimeout ?? defaults.IdleTimeout,
        MaxFailedAuth = MaxFailedAuth ?? defaults.MaxFailedAuth,
        FailedAuthWindow = FailedAuthWindow ?? defaults.FailedAuthWindow,
        LockDuration = LockDuration ?? defaults.LockDuration,
        ExtraRedirectHosts = ExtraRedirectHosts is null ? defaults.ExtraRedirectHosts : [.. ExtraRedirectHosts],
    };
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(RemoteAccessSettingsDto))]
internal sealed partial class RemoteAccessJsonContext : JsonSerializerContext;
