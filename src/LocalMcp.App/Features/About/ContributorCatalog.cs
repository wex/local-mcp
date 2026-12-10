using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LocalMcp.App.Features.About;

/// <summary>One person in the About page's Contributors list.</summary>
/// <param name="Login">GitHub user name.</param>
/// <param name="Profile">Their GitHub profile, <c>https://github.com/&lt;login&gt;</c>.</param>
/// <param name="Contributions">Commits counted by GitHub.</param>
internal sealed record Contributor(string Login, Uri Profile, int Contributions);

/// <summary>
/// The contributors embedded in the app (PLAN 7f): <c>contributors.json</c> next to this file,
/// written by the release workflow from the GitHub API (<c>build/contributors.ps1</c>) and
/// checked in for local builds. Read once; the page makes no network call. A missing or
/// malformed file gives an empty list and a warning in the log, never an error.
/// </summary>
internal sealed partial class ContributorCatalog
{
    /// <summary>The manifest name of the embedded file (the <c>LogicalName</c> in the App project).</summary>
    internal const string ResourceName = "LocalMcp.App.Features.About.contributors.json";

    /// <summary>The only <c>schemaVersion</c> this build reads.</summary>
    internal const int SchemaVersion = 1;

    private const int MaxBytes = 1024 * 1024;

    /// <summary>Reads the file embedded in the app.</summary>
    public ContributorCatalog(ILogger<ContributorCatalog>? logger = null)
        : this(() => typeof(ContributorCatalog).Assembly.GetManifestResourceStream(ResourceName), logger ?? (ILogger)NullLogger.Instance)
    {
    }

    /// <summary>Reads the file from <paramref name="open"/>, which returns null when there is none.</summary>
    internal ContributorCatalog(Func<Stream?> open, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(logger);
        Contributors = Load(open, logger);
    }

    /// <summary>Most contributions first, then by login.</summary>
    public IReadOnlyList<Contributor> Contributors { get; }

    /// <summary>
    /// Parses the file. Throws <see cref="JsonException"/> on invalid JSON and
    /// <see cref="FormatException"/> when the shape is wrong. Entries whose login or profile
    /// address is not a GitHub one are left out.
    /// </summary>
    internal static IReadOnlyList<Contributor> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("The contributors file is not a JSON object.");
        }

        if (!root.TryGetProperty("schemaVersion", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var schemaVersion)
            || schemaVersion != SchemaVersion)
        {
            throw new FormatException($"The contributors file does not have schemaVersion {SchemaVersion}.");
        }

        if (!root.TryGetProperty("contributors", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("The contributors file has no 'contributors' array.");
        }

        var result = new List<Contributor>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("An entry of 'contributors' is not an object.");
            }

            var login = StringProperty(entry, "login");
            var url = StringProperty(entry, "url");
            if (!entry.TryGetProperty("contributions", out var count)
                || count.ValueKind != JsonValueKind.Number
                || !count.TryGetInt32(out var contributions)
                || contributions < 0)
            {
                throw new FormatException("An entry of 'contributors' has no valid 'contributions' count.");
            }

            // Only https://github.com/<login> is ever linked (AboutLinks).
            if (!AboutLinks.IsLogin(login)
                || !Uri.TryCreate(url, UriKind.Absolute, out var profile)
                || !string.Equals(AboutLinks.ProfileLogin(profile), login, StringComparison.OrdinalIgnoreCase)
                || !seen.Add(login!))
            {
                continue;
            }

            result.Add(new Contributor(login!, profile, contributions));
        }

        return [.. result
            .OrderByDescending(c => c.Contributions)
            .ThenBy(c => c.Login, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Login, StringComparer.Ordinal)];
    }

    private static IReadOnlyList<Contributor> Load(Func<Stream?> open, ILogger logger)
    {
        try
        {
            using var stream = open();
            if (stream is null)
            {
                LogMissing(logger, ResourceName);
                return [];
            }

            if (stream.CanSeek && stream.Length > MaxBytes)
            {
                throw new FormatException("The contributors file is larger than 1 MiB.");
            }

            using var reader = new StreamReader(stream);
            var contributors = Parse(reader.ReadToEnd());
            LogLoaded(logger, contributors.Count);
            return contributors;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or IOException)
        {
            LogMalformed(logger, ex);
            return [];
        }
    }

    private static string? StringProperty(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The contributors file {Resource} is not embedded in the app; the About page shows no contributors.")]
    private static partial void LogMissing(ILogger logger, string resource);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The embedded contributors file could not be read; the About page shows no contributors.")]
    private static partial void LogMalformed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Read {Count} contributors from the embedded file.")]
    private static partial void LogLoaded(ILogger logger, int count);
}
