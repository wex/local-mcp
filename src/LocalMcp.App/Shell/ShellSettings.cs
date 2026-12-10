using System.IO;
using System.Text.Json;
using LocalMcp.Core.Runtime;
using Microsoft.Extensions.Logging;

namespace LocalMcp.App.Shell;

/// <summary>
/// Settings of the shell itself, kept in <c>shell.json</c> in the settings directory. Properties
/// the app no longer uses are ignored when read and dropped at the next save, such as
/// <c>TrayHintShown</c> from the days when closing the window kept the app in the tray.
/// </summary>
public sealed record ShellSettings
{
    /// <summary>Title of the page shown last, reopened at the next start.</summary>
    public string? LastPage { get; init; }

    /// <summary>
    /// Full type name of the page shown last. Titles are translated, so after a language change
    /// <see cref="LastPage"/> no longer matches and the page is found by its type.
    /// </summary>
    public string? LastPageType { get; init; }

    /// <summary>
    /// UI language: null follows Windows' display language, otherwise one of
    /// <see cref="Localization.UiLanguage.Supported"/>. Applied at the next start (PLAN 7d).
    /// </summary>
    public string? Language { get; init; }
}

/// <summary>Loads and saves <see cref="ShellSettings"/>. A missing or unreadable file gives the defaults.</summary>
public sealed partial class ShellSettingsStore
{
    public const string FileName = "shell.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly Lock _gate = new();
    private readonly ILogger<ShellSettingsStore> _logger;
    private ShellSettings? _cached;

    public ShellSettingsStore(AppPaths paths, ILogger<ShellSettingsStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        FilePath = Path.Combine(paths.SettingsDirectory, FileName);
        _logger = logger;
    }

    public string FilePath { get; }

    /// <summary>
    /// Reads only the language from <c>shell.json</c> under <paramref name="paths"/>, before the
    /// host exists (the UI culture must be set before any window). Any problem gives null.
    /// </summary>
    public static string? ReadLanguage(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            var path = Path.Combine(paths.SettingsDirectory, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<ShellSettings>(stream, JsonOptions)?.Language;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public ShellSettings Load()
    {
        lock (_gate)
        {
            return _cached ??= Read();
        }
    }

    /// <summary>Applies <paramref name="change"/> to the current settings and saves the result.</summary>
    public ShellSettings Update(Func<ShellSettings, ShellSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var updated = change(_cached ??= Read());
            if (updated == _cached)
            {
                return updated;
            }

            _cached = updated;
            Write(updated);
            return updated;
        }
    }

    private ShellSettings Read()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new ShellSettings();
            }

            using var stream = File.OpenRead(FilePath);
            return JsonSerializer.Deserialize<ShellSettings>(stream, JsonOptions) ?? new ShellSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogReadFailed(FilePath, ex);
            return new ShellSettings();
        }
    }

    private void Write(ShellSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Shell settings are conveniences; failing to save them must not break the app.
            LogWriteFailed(FilePath, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read shell settings from {Path}; using defaults.")]
    private partial void LogReadFailed(string path, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save shell settings to {Path}.")]
    private partial void LogWriteFailed(string path, Exception exception);
}
