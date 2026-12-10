using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Clients;

/// <summary>
/// <see cref="IHttpTransportSettings"/> on a JSON file, <c>http-transport.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/>.
/// </summary>
/// <remarks>
/// A missing file means the defaults (HTTP off). A file that cannot be read, does not parse,
/// comes from a newer schema version or holds invalid values is never overwritten:
/// <see cref="Current"/> falls back to the defaults (so HTTP stays off) and
/// <see cref="Problem"/> says why; a save reads the file again first and fails with
/// <see cref="ErrorCode.Internal"/> while it is still unusable.
/// </remarks>
internal sealed class JsonHttpTransportSettings : IHttpTransportSettings, IDisposable
{
    public const string FileName = "http-transport.json";

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private HttpTransportOptions? _current;
    private string? _problem;

    public JsonHttpTransportSettings(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public HttpTransportOptions Current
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
                    : $"The HTTP settings file '{FilePath}' {_problem}, so HTTP is off. The file is left unchanged; fix or move it, then save again.";
            }
        }
    }

    public async Task SaveAsync(HttpTransportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Check();
        if (errors.Count > 0)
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
                        $"The HTTP settings file '{FilePath}' {_problem}. It has been left unchanged; fix or move it, then save again.");
                }
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(HttpTransportSettingsDto.From(options), HttpTransportJsonContext.Default.HttpTransportSettingsDto);
            try
            {
                await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LocalMcpException(ErrorCode.Internal, $"The HTTP settings file '{FilePath}' could not be saved: {ex.Message}", ex);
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
        var defaults = new HttpTransportOptions();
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

    private HttpTransportOptions Read(HttpTransportOptions defaults)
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

        HttpTransportSettingsDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, HttpTransportJsonContext.Default.HttpTransportSettingsDto);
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

        if (dto.SchemaVersion > HttpTransportSettingsDto.CurrentSchemaVersion)
        {
            throw new UnusableFileException(
                $"was written by a newer version of local-mcp (schema version {dto.SchemaVersion}, this version reads {HttpTransportSettingsDto.CurrentSchemaVersion})");
        }

        var options = dto.ToOptions(defaults);
        var errors = options.Check();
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

/// <summary>On-disk shape of <c>http-transport.json</c>. Missing values take the defaults.</summary>
internal sealed class HttpTransportSettingsDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public bool? Enabled { get; set; }

    public int? Port { get; set; }

    public TimeSpan? IdleTimeout { get; set; }

    public static HttpTransportSettingsDto From(HttpTransportOptions options) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Enabled = options.Enabled,
        Port = options.Port,
        IdleTimeout = options.IdleTimeout,
    };

    public HttpTransportOptions ToOptions(HttpTransportOptions defaults) => defaults with
    {
        Enabled = Enabled ?? defaults.Enabled,
        Port = Port ?? defaults.Port,
        IdleTimeout = IdleTimeout ?? defaults.IdleTimeout,
    };
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(HttpTransportSettingsDto))]
internal sealed partial class HttpTransportJsonContext : JsonSerializerContext;
