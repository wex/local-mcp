using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Scripts;

namespace LocalMcp.Core.Packages;

/// <summary>What <see cref="PackageReader"/> found in a package, all of it checked.</summary>
internal sealed record PackageContents(
    string AppVersion,
    DateTimeOffset CreatedAt,
    string CreatedBy,
    string Note,
    string? WorkspaceName,
    IReadOnlyList<TableItemDto> Tables,
    string? WorkspaceFile,
    IReadOnlyList<ScriptTemplate> Scripts,
    IReadOnlyList<ProfileTemplate> Profiles);

/// <summary>
/// Reads a project package as untrusted input (WP 6B). Every rule failure is a
/// <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/> and a message for the user.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The file and the archive: size cap, entry count cap; not a zip, an encrypted entry or a
/// damaged archive is refused.</item>
/// <item>Every entry name, known or not: no absolute path, drive letter, backslash, <c>.</c> or
/// <c>..</c> segment, control character, link (Unix symlink mode or a Windows reparse point
/// attribute), and no two entries whose names differ only in case.</item>
/// <item>Known entries (<see cref="ProjectPackageFormat"/>) only, at the root; unknown entries are
/// never read or written anywhere. Each has a size cap, and an entry above
/// <see cref="ProjectPackageLimits.RatioCheckAboveBytes"/> a compression-ratio cap. Sizes are
/// counted while unpacking, so an entry that unpacks to more than it declares is refused too.</item>
/// <item>The manifest: format name, a version this app reads (a newer one is refused with its
/// own message), required fields and their lengths, names by the app's rules, and the lists
/// matching the entries that are there. Scripts pass the script library's rules and profile
/// templates build a valid connection string.</item>
/// <item>The DuckDB file is written to <paramref name="workspaceFile"/> only, a name the caller
/// chose in its own folder; the caller reads it like any untrusted DuckDB file.</item>
/// </list>
/// Nothing in the package is executed.
/// </remarks>
internal static class PackageReader
{
    private const int MaxEntryNameLength = 260;

    public static async Task<PackageContents> ReadAsync(string path, string workspaceFile, ProjectPackageLimits limits, CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refused("The file could not be opened.", ex);
        }

        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > limits.MaxPackageBytes)
            {
                throw Refused($"The file is larger than a package may be ({Size(limits.MaxPackageBytes)}).");
            }

            ZipArchive archive;
            try
            {
                archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException ex)
            {
                throw Refused("The file is not a local-mcp package (it is not a zip archive, or the archive is damaged).", ex);
            }

            using (archive)
            {
                try
                {
                    return await ReadArchiveAsync(archive, workspaceFile, limits, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    throw Refused("The package is damaged: an entry could not be unpacked.", ex);
                }
            }
        }
    }

    private static async Task<PackageContents> ReadArchiveAsync(ZipArchive archive, string workspaceFile, ProjectPackageLimits limits, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > limits.MaxEntries)
        {
            throw Refused($"The package has more entries than a package may have ({limits.MaxEntries.ToString(CultureInfo.InvariantCulture)}).");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            CheckName(entry);
            if (!seen.Add(entry.FullName.TrimEnd('/')))
            {
                throw Refused("The package has two entries with the same name.");
            }

            if (entry.FullName is ProjectPackageFormat.ManifestEntry or ProjectPackageFormat.WorkspaceEntry or ProjectPackageFormat.ScriptsEntry or ProjectPackageFormat.ProfilesEntry)
            {
                if (entry.IsEncrypted)
                {
                    throw Refused("The package has an encrypted entry.");
                }

                known[entry.FullName] = entry;
            }
        }

        long total = 0;
        foreach (var entry in known.Values)
        {
            var cap = entry.FullName switch
            {
                ProjectPackageFormat.WorkspaceEntry => limits.MaxWorkspaceBytes,
                ProjectPackageFormat.ScriptsEntry => limits.MaxScriptsBytes,
                _ => limits.MaxJsonBytes,
            };
            if (entry.Length > cap)
            {
                throw Refused($"'{entry.FullName}' is larger than it may be ({Size(cap)}).");
            }

            if (entry.Length > limits.RatioCheckAboveBytes && entry.Length > Math.Max(entry.CompressedLength, 1) * limits.MaxCompressionRatio)
            {
                throw Refused($"'{entry.FullName}' unpacks to far more than its packed size, which no real package does.");
            }

            total += entry.Length;
        }

        if (total > limits.MaxTotalBytes)
        {
            throw Refused($"The package unpacks to more than a package may ({Size(limits.MaxTotalBytes)}).");
        }

        if (!known.TryGetValue(ProjectPackageFormat.ManifestEntry, out var manifestEntry))
        {
            throw Refused("The file is not a local-mcp package: it has no manifest.json.");
        }

        var manifest = Deserialize(await ReadBytesAsync(manifestEntry, limits.MaxJsonBytes, cancellationToken).ConfigureAwait(false), PackageJsonContext.Default.ManifestDto, ProjectPackageFormat.ManifestEntry);
        CheckManifest(manifest);

        // The workspace: declared in the manifest exactly when the file is there.
        string? workspaceName = null;
        IReadOnlyList<TableItemDto> tables = [];
        string? extracted = null;
        known.TryGetValue(ProjectPackageFormat.WorkspaceEntry, out var workspaceEntry);
        if ((manifest.Workspace is null) != (workspaceEntry is null))
        {
            throw Refused("The manifest and the package's tables do not match.");
        }

        if (manifest.Workspace is { } workspace && workspaceEntry is not null)
        {
            workspaceName = workspace.Name;
            tables = CheckTables(workspace.Tables);
            await ExtractAsync(workspaceEntry, workspaceFile, limits.MaxWorkspaceBytes, cancellationToken).ConfigureAwait(false);
            extracted = workspaceFile;
        }

        var scripts = await ReadListAsync(
            known,
            ProjectPackageFormat.ScriptsEntry,
            manifest.Scripts,
            limits.MaxScriptsBytes,
            bytes => Deserialize(bytes, PackageJsonContext.Default.ScriptsFileDto, ProjectPackageFormat.ScriptsEntry).Scripts,
            ToScript,
            s => s.Name,
            limits,
            cancellationToken).ConfigureAwait(false);

        var profiles = await ReadListAsync(
            known,
            ProjectPackageFormat.ProfilesEntry,
            manifest.Profiles,
            limits.MaxJsonBytes,
            bytes => Deserialize(bytes, PackageJsonContext.Default.ProfilesFileDto, ProjectPackageFormat.ProfilesEntry).Profiles,
            ToProfile,
            p => p.Name,
            limits,
            cancellationToken).ConfigureAwait(false);

        if (extracted is null && scripts.Count == 0 && profiles.Count == 0)
        {
            throw Refused("The package is empty.");
        }

        return new PackageContents(
            manifest.AppVersion!,
            manifest.CreatedAt!.Value,
            manifest.CreatedBy ?? string.Empty,
            manifest.Note ?? string.Empty,
            workspaceName,
            tables,
            extracted,
            scripts,
            profiles);
    }

    /// <summary>The rules for every entry name (see the remarks).</summary>
    private static void CheckName(ZipArchiveEntry entry)
    {
        var name = entry.FullName;
        if (name.Length == 0 || name.Length > MaxEntryNameLength || name[0] == '/' || name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal) || name.Any(char.IsControl))
        {
            throw Refused("The package has an entry with a name that is not allowed (an absolute path, a drive, a backslash or a control character).");
        }

        var segments = name.EndsWith('/') ? name[..^1].Split('/') : name.Split('/');
        if (segments.Any(s => s.Length == 0 || s == "." || s == ".."))
        {
            throw Refused("The package has an entry whose path leads outside the package ('..') or is not a plain path.");
        }

        // Unix mode in the high 16 bits (symlink 0xA000), DOS attributes in the low byte (reparse point 0x400).
        var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixType == 0xA000 || (entry.ExternalAttributes & 0x400) != 0)
        {
            throw Refused("The package has an entry that is a link.");
        }
    }

    private static void CheckManifest(ManifestDto manifest)
    {
        if (!string.Equals(manifest.Format, ProjectPackageFormat.FormatName, StringComparison.Ordinal))
        {
            throw Refused("The file is not a local-mcp package: its manifest is of another kind.");
        }

        if (manifest.FormatVersion > ProjectPackageFormat.Version)
        {
            throw Refused($"The package was made by a newer version of local-mcp (package format {manifest.FormatVersion.ToString(CultureInfo.InvariantCulture)}; this version reads format {ProjectPackageFormat.Version.ToString(CultureInfo.InvariantCulture)}). Update local-mcp and open it again.");
        }

        if (manifest.FormatVersion < 1)
        {
            throw Refused("The package manifest has no valid format version.");
        }

        if (manifest.AppVersion is not { Length: > 0 and <= 64 } || manifest.CreatedAt is null)
        {
            throw Refused("The package manifest is missing the app version or the creation time.");
        }

        if (manifest.CreatedBy is { Length: > ProjectPackageFormat.MaxLabelLength } || manifest.Note is { Length: > ProjectPackageFormat.MaxNoteLength })
        {
            throw Refused("The package manifest has a label or note that is too long.");
        }

        if (manifest.Workspace is { } workspace && !SavedWorkspaceNames.IsValid(workspace.Name))
        {
            throw Refused("The package manifest has a saved workspace name that is not valid.");
        }
    }

    private static List<TableItemDto> CheckTables(List<TableItemDto?>? tables)
    {
        var result = new List<TableItemDto>();
        foreach (var table in tables ?? [])
        {
            if (table?.Name is not { Length: > 0 and <= 200 } || table.SourceProfiles?.Any(p => !ProfileValidator.IsValidName(p)) == true)
            {
                throw Refused("The package manifest lists a table with a name or source profile that is not valid.");
            }

            result.Add(table);
        }

        if (result.Count > 10_000)
        {
            throw Refused("The package manifest lists too many tables.");
        }

        return result;
    }

    /// <summary>Reads scripts.json or profiles.json, which must hold exactly what the manifest lists.</summary>
    private static async Task<IReadOnlyList<T>> ReadListAsync<TDto, T>(
        Dictionary<string, ZipArchiveEntry> known,
        string entryName,
        List<string?>? listed,
        long cap,
        Func<byte[], List<TDto?>?> parse,
        Func<TDto?, T> convert,
        Func<T, string> nameOf,
        ProjectPackageLimits limits,
        CancellationToken cancellationToken)
    {
        known.TryGetValue(entryName, out var entry);
        if ((listed is null) != (entry is null))
        {
            throw Refused($"The manifest and {entryName} do not match.");
        }

        if (entry is null || listed is null)
        {
            return [];
        }

        var items = parse(await ReadBytesAsync(entry, cap, cancellationToken).ConfigureAwait(false));
        if (items is null || items.Count > limits.MaxItems || listed.Count != items.Count)
        {
            throw Refused($"The manifest and {entryName} do not match.");
        }

        var result = items.Select(convert).ToList();
        var names = result.Select(nameOf).ToList();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count
            || !names.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(listed.Select(n => n ?? string.Empty).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
        {
            throw Refused($"The manifest and {entryName} do not match.");
        }

        return result;
    }

    private static ScriptTemplate ToScript(ScriptDto? dto)
    {
        if (dto?.Name is null || dto.Source is null)
        {
            throw Refused("A script in the package has no name or no source.");
        }

        var parameters = new List<ScriptParameter>();
        foreach (var p in dto.Parameters ?? [])
        {
            if (p?.Name is null)
            {
                throw Refused($"A parameter of the script '{Shown(dto.Name)}' has no name.");
            }

            parameters.Add(new ScriptParameter(p.Name, p.Description ?? string.Empty, p.Required));
        }

        var script = new ScriptTemplate(dto.Name, dto.Description ?? string.Empty, dto.Source, parameters);
        try
        {
            // The library's own rules (names, lengths, parameters), checked before anything is shown.
            ScriptValidator.Validate(new SavedScript { Name = script.Name, Description = script.Description, Source = script.Source, Parameters = script.Parameters });
        }
        catch (LocalMcpException ex)
        {
            throw Refused($"The script '{Shown(dto.Name)}' in the package is not valid: {ex.Message}", ex);
        }

        return script;
    }

    private static ProfileTemplate ToProfile(ProfileTemplateDto? dto)
    {
        if (dto?.Name is null || !ProfileValidator.IsValidName(dto.Name))
        {
            throw Refused("A profile template in the package has no valid name.");
        }

        DatabaseKind? kind = dto.Kind?.ToUpperInvariant() switch
        {
            "POSTGRESQL" => DatabaseKind.PostgreSql,
            "MYSQL" => DatabaseKind.MySql,
            "SQLITE" => DatabaseKind.Sqlite,
            _ => null,
        };
        if (kind is null)
        {
            throw Refused($"The profile template '{dto.Name}' has an unknown database kind.");
        }

        if (dto.Port is < 1 or > 65535 || Longer(dto.Host, 1000) || Longer(dto.Database, 4000) || Longer(dto.Username, 200) || Longer(dto.Description, 4000) || dto.Options?.Count > 32)
        {
            throw Refused($"The profile template '{dto.Name}' has a value that is out of range.");
        }

        // Only the options the app knows; others are left out.
        var allowed = ProfileTemplates.OptionsOf(kind.Value);
        var options = (dto.Options ?? [])
            .Where(o => allowed.Contains(o.Key, StringComparer.Ordinal) && o.Value is not null)
            .ToDictionary(o => o.Key, o => o.Value!, StringComparer.Ordinal);
        var template = new ProfileTemplate(dto.Name, dto.Description ?? string.Empty, kind.Value, dto.Host, dto.Port, dto.Database, dto.Username, options);
        try
        {
            var connectionString = ProfileTemplates.ConnectionString(template);
            ProfileValidator.Validate(new Profile { Name = template.Name, Kind = template.Kind, ConnectionString = connectionString });
        }
        catch (LocalMcpException ex)
        {
            throw Refused($"The profile template '{dto.Name}' is not valid: {ex.Message}", ex);
        }

        return template;
    }

    private static async Task<byte[]> ReadBytesAsync(ZipArchiveEntry entry, long cap, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await CopyBoundedAsync(entry, buffer, cap, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static async Task ExtractAsync(ZipArchiveEntry entry, string target, long cap, CancellationToken cancellationToken)
    {
        var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        await using (output.ConfigureAwait(false))
        {
            await CopyBoundedAsync(entry, output, cap, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Unpacks an entry, refusing more bytes than it declares or than <paramref name="cap"/>.</summary>
    private static async Task CopyBoundedAsync(ZipArchiveEntry entry, Stream output, long cap, CancellationToken cancellationToken)
    {
        var limit = Math.Min(entry.Length, cap);
        var input = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (input.ConfigureAwait(false))
        {
            var buffer = new byte[1 << 16];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > limit)
                {
                    throw Refused($"'{entry.FullName}' unpacks to more than it declares or than it may be.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            if (total != entry.Length)
            {
                throw Refused($"'{entry.FullName}' is damaged: it unpacks to another size than it declares.");
            }
        }
    }

    private static T Deserialize<T>(byte[] bytes, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string entry)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, type) ?? throw Refused($"{entry} in the package is empty.");
        }
        catch (JsonException ex)
        {
            throw Refused($"{entry} in the package is not valid JSON of the expected shape.", ex);
        }
    }

    private static bool Longer(string? value, int max) => value is not null && (value.Length > max || value.Any(char.IsControl));

    private static string Shown(string name) => name.Length <= 64 ? name : string.Concat(name.AsSpan(0, 64), "...");

    private static string Size(long bytes) => Workspace.WorkspaceSettingsRules.FormatBytes(bytes);

    internal static LocalMcpException Refused(string reason, Exception? inner = null) =>
        new(ErrorCode.Usage, "The package cannot be opened. " + reason, inner);
}
