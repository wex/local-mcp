using System.IO.Compression;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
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
    IReadOnlyList<PackageScript> Scripts,
    IReadOnlyList<ProfileTemplate> Profiles,
    IReadOnlyList<ApiTemplate> Apis);

/// <summary>
/// A script of a package with its language (PLAN 7h). <see cref="ScriptTemplate"/>, the
/// contract's shape for the preview, has no language, so it rides along here.
/// </summary>
internal sealed record PackageScript(ScriptTemplate Template, ScriptLanguage Language)
{
    public string Name => Template.Name;
}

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
/// matching the entries that are there. Scripts pass the script library's rules, profile
/// templates build a valid connection string and API templates pass the API store's rules
/// (<see cref="ApiTemplates"/>).</item>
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
            throw Refused(CoreText.Message("Package.NotOpened"), ex);
        }

        await using (stream.ConfigureAwait(false))
        {
            if (stream.Length > limits.MaxPackageBytes)
            {
                throw Refused(CoreText.Message("Package.TooLarge", Size(limits.MaxPackageBytes)));
            }

            ZipArchive archive;
            try
            {
                archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException ex)
            {
                throw Refused(CoreText.Message("Package.NotZip"), ex);
            }

            using (archive)
            {
                try
                {
                    return await ReadArchiveAsync(archive, workspaceFile, limits, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    throw Refused(CoreText.Message("Package.EntryDamaged"), ex);
                }
            }
        }
    }

    private static async Task<PackageContents> ReadArchiveAsync(ZipArchive archive, string workspaceFile, ProjectPackageLimits limits, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > limits.MaxEntries)
        {
            throw Refused(CoreText.Message("Package.TooManyEntries", limits.MaxEntries));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            CheckName(entry);
            if (!seen.Add(entry.FullName.TrimEnd('/')))
            {
                throw Refused(CoreText.Message("Package.DuplicateEntry"));
            }

            if (entry.FullName is ProjectPackageFormat.ManifestEntry or ProjectPackageFormat.WorkspaceEntry or ProjectPackageFormat.ScriptsEntry or ProjectPackageFormat.ProfilesEntry or ProjectPackageFormat.ApisEntry)
            {
                if (entry.IsEncrypted)
                {
                    throw Refused(CoreText.Message("Package.Encrypted"));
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
                throw Refused(CoreText.Message("Package.EntryTooLarge", entry.FullName, Size(cap)));
            }

            if (entry.Length > limits.RatioCheckAboveBytes && entry.Length > Math.Max(entry.CompressedLength, 1) * limits.MaxCompressionRatio)
            {
                throw Refused(CoreText.Message("Package.EntryRatio", entry.FullName));
            }

            total += entry.Length;
        }

        if (total > limits.MaxTotalBytes)
        {
            throw Refused(CoreText.Message("Package.TotalTooLarge", Size(limits.MaxTotalBytes)));
        }

        if (!known.TryGetValue(ProjectPackageFormat.ManifestEntry, out var manifestEntry))
        {
            throw Refused(CoreText.Message("Package.NoManifest"));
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
            throw Refused(CoreText.Message("Package.TablesMismatch"));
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

        // API templates (PLAN 7i), checked with the API store's rules.
        var apis = await ReadListAsync(
            known,
            ProjectPackageFormat.ApisEntry,
            manifest.Apis,
            limits.MaxJsonBytes,
            bytes => Deserialize(bytes, PackageJsonContext.Default.ApisFileDto, ProjectPackageFormat.ApisEntry).Apis,
            ApiTemplates.Read,
            a => a.Name,
            limits,
            cancellationToken).ConfigureAwait(false);

        if (extracted is null && scripts.Count == 0 && profiles.Count == 0 && apis.Count == 0)
        {
            throw Refused(CoreText.Message("Package.Empty"));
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
            profiles,
            apis);
    }

    /// <summary>The rules for every entry name (see the remarks).</summary>
    private static void CheckName(ZipArchiveEntry entry)
    {
        var name = entry.FullName;
        if (name.Length == 0 || name.Length > MaxEntryNameLength || name[0] == '/' || name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal) || name.Any(char.IsControl))
        {
            throw Refused(CoreText.Message("Package.BadEntryName"));
        }

        var segments = name.EndsWith('/') ? name[..^1].Split('/') : name.Split('/');
        if (segments.Any(s => s.Length == 0 || s == "." || s == ".."))
        {
            throw Refused(CoreText.Message("Package.EntryOutside"));
        }

        // Unix mode in the high 16 bits (symlink 0xA000), DOS attributes in the low byte (reparse point 0x400).
        var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixType == 0xA000 || (entry.ExternalAttributes & 0x400) != 0)
        {
            throw Refused(CoreText.Message("Package.EntryLink"));
        }
    }

    private static void CheckManifest(ManifestDto manifest)
    {
        if (!string.Equals(manifest.Format, ProjectPackageFormat.FormatName, StringComparison.Ordinal))
        {
            throw Refused(CoreText.Message("Package.OtherKind"));
        }

        if (manifest.FormatVersion > ProjectPackageFormat.Version)
        {
            throw Refused(CoreText.Message("Package.Newer", manifest.FormatVersion, ProjectPackageFormat.Version));
        }

        if (manifest.FormatVersion < 1)
        {
            throw Refused(CoreText.Message("Package.NoFormatVersion"));
        }

        if (manifest.AppVersion is not { Length: > 0 and <= 64 } || manifest.CreatedAt is null)
        {
            throw Refused(CoreText.Message("Package.NoAppVersion"));
        }

        if (manifest.CreatedBy is { Length: > ProjectPackageFormat.MaxLabelLength } || manifest.Note is { Length: > ProjectPackageFormat.MaxNoteLength })
        {
            throw Refused(CoreText.Message("Package.LabelTooLong"));
        }

        if (manifest.Workspace is { } workspace && !SavedWorkspaceNames.IsValid(workspace.Name))
        {
            throw Refused(CoreText.Message("Package.BadWorkspaceName"));
        }
    }

    private static List<TableItemDto> CheckTables(List<TableItemDto?>? tables)
    {
        var result = new List<TableItemDto>();
        foreach (var table in tables ?? [])
        {
            if (table?.Name is not { Length: > 0 and <= 200 } || table.SourceProfiles?.Any(p => !ProfileValidator.IsValidName(p)) == true)
            {
                throw Refused(CoreText.Message("Package.BadTable"));
            }

            result.Add(table);
        }

        if (result.Count > 10_000)
        {
            throw Refused(CoreText.Message("Package.TooManyTables"));
        }

        return result;
    }

    /// <summary>Reads scripts.json, profiles.json or apis.json, which must hold exactly what the manifest lists.</summary>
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
            throw Refused(CoreText.Message("Package.EntryMismatch", entryName));
        }

        if (entry is null || listed is null)
        {
            return [];
        }

        var items = parse(await ReadBytesAsync(entry, cap, cancellationToken).ConfigureAwait(false));
        if (items is null || items.Count > limits.MaxItems || listed.Count != items.Count)
        {
            throw Refused(CoreText.Message("Package.EntryMismatch", entryName));
        }

        var result = items.Select(convert).ToList();
        var names = result.Select(nameOf).ToList();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count
            || !names.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(listed.Select(n => n ?? string.Empty).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
        {
            throw Refused(CoreText.Message("Package.EntryMismatch", entryName));
        }

        return result;
    }

    private static PackageScript ToScript(ScriptDto? dto)
    {
        if (dto?.Name is null || dto.Source is null)
        {
            throw Refused(CoreText.Message("Package.ScriptIncomplete"));
        }

        if (!SavedScriptDto.TryParseLanguage(dto.Language, out var language))
        {
            throw Refused(CoreText.Message("Package.ScriptInvalid", Shown(dto.Name), CoreText.Message("Script.UnknownLanguage", Shown(dto.Language!))));
        }

        var parameters = new List<ScriptParameter>();
        foreach (var p in dto.Parameters ?? [])
        {
            if (p?.Name is null)
            {
                throw Refused(CoreText.Message("Package.ParameterNoName", Shown(dto.Name)));
            }

            parameters.Add(new ScriptParameter(p.Name, p.Description ?? string.Empty, p.Required));
        }

        var script = new ScriptTemplate(dto.Name, dto.Description ?? string.Empty, dto.Source, parameters);
        try
        {
            // The library's own rules (names, lengths, parameters, a Python script's PEP 723
            // block), checked before anything is shown.
            var saved = new SavedScript { Name = script.Name, Description = script.Description, Language = language, Source = script.Source, Parameters = script.Parameters };
            ScriptValidator.Validate(saved);
            ScriptValidator.ValidatePython(saved);
        }
        catch (LocalMcpException ex)
        {
            throw Refused(CoreText.Message("Package.ScriptInvalid", Shown(dto.Name), ex.Message), ex);
        }

        return new PackageScript(script with { Language = language }, language);
    }

    private static ProfileTemplate ToProfile(ProfileTemplateDto? dto)
    {
        if (dto?.Name is null || !ProfileValidator.IsValidName(dto.Name))
        {
            throw Refused(CoreText.Message("Package.TemplateNoName"));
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
            throw Refused(CoreText.Message("Package.TemplateUnknownKind", dto.Name));
        }

        if (dto.Port is < 1 or > 65535 || Longer(dto.Host, 1000) || Longer(dto.Database, 4000) || Longer(dto.Username, 200) || Longer(dto.Description, 4000) || dto.Options?.Count > 32)
        {
            throw Refused(CoreText.Message("Package.TemplateOutOfRange", dto.Name));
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
            throw Refused(CoreText.Message("Package.TemplateInvalid", dto.Name, ex.Message), ex);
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
                    throw Refused(CoreText.Message("Package.EntryOverflow", entry.FullName));
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            if (total != entry.Length)
            {
                throw Refused(CoreText.Message("Package.EntrySizeMismatch", entry.FullName));
            }
        }
    }

    private static T Deserialize<T>(byte[] bytes, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, string entry)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, type) ?? throw Refused(CoreText.Message("Package.EntryEmpty", entry));
        }
        catch (JsonException ex)
        {
            throw Refused(CoreText.Message("Package.EntryNotJson", entry), ex);
        }
    }

    private static bool Longer(string? value, int max) => value is not null && (value.Length > max || value.Any(char.IsControl));

    internal static string Shown(string name) => name.Length <= 64 ? name : string.Concat(name.AsSpan(0, 64), "...");

    private static string Size(long bytes) => Workspace.WorkspaceSettingsRules.FormatBytes(bytes);

    internal static LocalMcpException Refused(string reason, Exception? inner = null) =>
        CoreText.Error(ErrorCode.Usage, inner, "Package.Refused", reason);
}
