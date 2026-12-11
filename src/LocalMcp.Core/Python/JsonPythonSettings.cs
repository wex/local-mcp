using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Python;

/// <summary>
/// <see cref="IPythonSettings"/> on a JSON file, <c>python.json</c> in
/// <see cref="AppPaths.SettingsDirectory"/> (PLAN 7h).
/// </summary>
/// <remarks>
/// Behaves like the other settings stores: a missing file means the defaults (Python off); a
/// file that cannot be read, does not parse, comes from a newer schema version or holds invalid
/// values is never overwritten, <see cref="Current"/> falls back to the defaults (so Python
/// stays off) and <see cref="Problem"/> says why. A save first reads the file again, so once the
/// user has fixed or moved it, saving works; until then it fails with
/// <see cref="ErrorCode.Internal"/>. Saves are atomic. Besides
/// <see cref="PythonSettings.Check"/>, every allowed package must be a valid project name; the
/// names are stored PEP 503 normalised, without duplicates.
/// </remarks>
internal sealed class JsonPythonSettings : IPythonSettings, IDisposable
{
    public const string FileName = "python.json";

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private PythonSettings? _current;
    private string? _problem;

    public JsonPythonSettings(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
    }

    public event EventHandler? Changed;

    public string FilePath { get; }

    public PythonSettings Current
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

    /// <summary>Why the file is not used, or null.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _problem is null ? null : CoreText.Message("Python.FileProblem", FilePath, _problem);
            }
        }
    }

    /// <summary>Every problem with <paramref name="settings"/>: <see cref="PythonSettings.Check"/> plus the package names.</summary>
    public static IReadOnlyList<string> Validate(PythonSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = settings.Check().ToList();
        if (settings.AllowedPackages is not null)
        {
            var bad = settings.AllowedPackages.Where(p => !PythonPackageNames.IsValid(p?.Trim())).Take(5).ToList();
            if (bad.Count > 0)
            {
                errors.Add(CoreText.Message("Python.BadPackageName", string.Join(", ", bad.Select(b => $"'{Shorten(b)}'"))));
            }
        }

        return errors;
    }

    /// <summary><paramref name="settings"/> with its package names trimmed, PEP 503 normalised and without duplicates.</summary>
    public static PythonSettings Normalize(PythonSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with
        {
            AllowedPackages = [.. (settings.AllowedPackages ?? []).Select(p => PythonPackageNames.Normalize(p.Trim())).Distinct(StringComparer.Ordinal)],
        };
    }

    public async Task SaveAsync(PythonSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = Validate(settings);
        if (errors.Count > 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, CoreText.Join(" ", errors));
        }

        settings = Normalize(settings);
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                Reload();
                if (_problem is not null)
                {
                    throw CoreText.Error(ErrorCode.Internal, "Python.FileUnusable", FilePath, _problem);
                }
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(PythonSettingsDto.From(settings), PythonSettingsJsonContext.Default.PythonSettingsDto);
            try
            {
                await AtomicFile.WriteAllBytesAsync(FilePath, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw CoreText.Error(ErrorCode.Internal, ex, "Python.FileNotSaved", FilePath, ex.Message);
            }

            lock (_lock)
            {
                _current = settings;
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
        var defaults = new PythonSettings();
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

    private PythonSettings Read(PythonSettings defaults)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnusableFileException(CoreText.Message("SettingsFile.CouldNotOpen", ex.Message));
        }

        PythonSettingsDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(bytes, PythonSettingsJsonContext.Default.PythonSettingsDto);
        }
        catch (JsonException ex)
        {
            throw new UnusableFileException(ex.LineNumber is { } line
                ? CoreText.Message("SettingsFile.NotJsonAtLine", line + 1)
                : CoreText.Message("SettingsFile.NotJson"));
        }

        if (dto is null)
        {
            throw new UnusableFileException(CoreText.Message("SettingsFile.Empty"));
        }

        if (dto.SchemaVersion <= 0)
        {
            throw new UnusableFileException(CoreText.Message("SettingsFile.NoSchemaVersion"));
        }

        if (dto.SchemaVersion > PythonSettingsDto.CurrentSchemaVersion)
        {
            throw new UnusableFileException(CoreText.Message("SettingsFile.Newer", dto.SchemaVersion, PythonSettingsDto.CurrentSchemaVersion));
        }

        var settings = dto.ToSettings(defaults);
        var errors = Validate(settings);
        if (errors.Count > 0)
        {
            throw new UnusableFileException(CoreText.Message("SettingsFile.InvalidValues", CoreText.Join(" ", errors)));
        }

        return Normalize(settings);
    }

#pragma warning disable CA1032, CA1064 // Private control-flow exception, never leaves this class.
    private sealed class UnusableFileException(string message) : Exception(message);
#pragma warning restore CA1032, CA1064
}

/// <summary>On-disk shape of <c>python.json</c>. Missing values take the defaults.</summary>
internal sealed class PythonSettingsDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public bool? Enabled { get; set; }

    public TimeSpan? Timeout { get; set; }

    public long? MemoryLimitBytes { get; set; }

#pragma warning disable CA2227 // A DTO for System.Text.Json.
    public List<string>? AllowedPackages { get; set; }
#pragma warning restore CA2227

    public static PythonSettingsDto From(PythonSettings settings) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        Enabled = settings.Enabled,
        Timeout = settings.Timeout,
        MemoryLimitBytes = settings.MemoryLimitBytes,
        AllowedPackages = [.. settings.AllowedPackages],
    };

    public PythonSettings ToSettings(PythonSettings defaults) => defaults with
    {
        Enabled = Enabled ?? defaults.Enabled,
        Timeout = Timeout ?? defaults.Timeout,
        MemoryLimitBytes = MemoryLimitBytes ?? defaults.MemoryLimitBytes,
        AllowedPackages = AllowedPackages is null ? defaults.AllowedPackages : [.. AllowedPackages],
    };
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(PythonSettingsDto))]
internal sealed partial class PythonSettingsJsonContext : JsonSerializerContext;
