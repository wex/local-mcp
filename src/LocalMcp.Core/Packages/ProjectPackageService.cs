using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Packages;

/// <summary>
/// Project packages (WP 6B, <see cref="IProjectPackageService"/>): export to a <c>.lmcp</c> file,
/// open one for a preview, import what the user ticks.
/// </summary>
/// <remarks>
/// API source templates (PLAN 7i) go in <c>apis.json</c>. They do not change the format
/// version: an app from before Wave 11 ignores the entry and the manifest's <c>apis</c> list.
/// API sources and profiles share one set of names, so an imported API may not take a
/// profile's name and an imported profile may not take an API's.
/// </remarks>
/// <remarks>
/// An opened package is unpacked into its own folder under
/// <c>&lt;data directory&gt;\package-import</c>; only <c>workspace.duckdb</c> is written there, as
/// <c>workspace.duckdb</c>, whatever the archive says. Folders left by a crash are removed when
/// the next package is opened.
/// </remarks>
internal sealed class ProjectPackageService : IProjectPackageService
{
    /// <summary>Folder under the data directory for opened packages.</summary>
    public const string ImportFolderName = "package-import";

    private readonly WorkspaceManager _workspaces;
    private readonly IProfileStore _profiles;
    private readonly IScriptLibrary _scripts;
    private readonly IApiSourceStore _apis;
    private readonly TimeProvider _time;
    private readonly ProjectPackageLimits _limits;
    private readonly string _importRoot;
    private readonly ConcurrentDictionary<Guid, OpenedPackage> _opened = new();

    /// <summary>Packages being opened right now: their folders exist but they are not in <see cref="_opened"/> yet.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _opening = new();

    public ProjectPackageService(WorkspaceManager workspaces, IProfileStore profiles, IScriptLibrary scripts, IApiSourceStore apis, AppPaths paths, TimeProvider time, ProjectPackageLimits limits)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _workspaces = workspaces;
        _profiles = profiles;
        _scripts = scripts;
        _apis = apis;
        _time = time;
        _limits = limits;
        _importRoot = Path.Combine(paths.DataDirectory, ImportFolderName);
    }

    /// <summary>The version written into manifests.</summary>
    internal static string AppVersion
    {
        get
        {
            var version = typeof(ProjectPackageService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(ProjectPackageService).Assembly.GetName().Version?.ToString()
                ?? "0";
            var plus = version.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? version[..plus] : version;
        }
    }

    public async Task<PackageExportResult> ExportAsync(PackageExportRequest request, string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (request.SavedWorkspace is null && request.Scripts.Count == 0 && request.Profiles.Count == 0 && request.Apis.Count == 0)
        {
            throw CoreText.Error(ErrorCode.Usage, "Package.ChooseContents");
        }

        if (request.CreatedBy.Length > ProjectPackageFormat.MaxLabelLength || request.Note.Length > ProjectPackageFormat.MaxNoteLength)
        {
            throw CoreText.Error(ErrorCode.Usage, "Package.LabelLimits", ProjectPackageFormat.MaxLabelLength, ProjectPackageFormat.MaxNoteLength);
        }

        // Everything is looked up before the file is started, so an unknown name writes nothing.
        var scripts = new List<SavedScript>();
        foreach (var name in request.Scripts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            scripts.Add(await _scripts.FindAsync(name, cancellationToken).ConfigureAwait(false)
                ?? throw CoreText.Error(ErrorCode.Usage, "Package.NoSavedScript", name));
        }

        var allProfiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        var templates = new List<ProfileTemplate>();
        foreach (var name in request.Profiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var profile = allProfiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw CoreText.Error(ErrorCode.Usage, "Package.NoProfile", name);
            templates.Add(ProfileTemplates.From(profile, request.IncludeUsernames));
        }

        var apis = new List<ApiTemplate>();
        if (request.Apis.Count > 0)
        {
            var allApis = await _apis.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in request.Apis.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var source = allApis.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw CoreText.Error(ErrorCode.Usage, "Package.NoApi", name);
                var template = ApiTemplates.From(source, request.IncludeApiHeaders);
                try
                {
                    // What is written must be what an import accepts.
                    ApiTemplates.Validate(template);
                }
                catch (LocalMcpException ex)
                {
                    throw CoreText.Error(ErrorCode.Usage, ex, "Package.ApiNotExported", source.Name, ex.Message);
                }

                apis.Add(template);
            }
        }

        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target) ?? throw CoreText.Error(ErrorCode.Usage, "Package.ChooseFileInFolder");
        var temp = Path.Combine(directory, "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var tables = 0;
        try
        {
            var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
            await using (output.ConfigureAwait(false))
            {
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    WorkspaceItemDto? workspace = null;
                    if (request.SavedWorkspace is { } savedName)
                    {
                        var entry = archive.CreateEntry(ProjectPackageFormat.WorkspaceEntry, CompressionLevel.Optimal);
                        SavedWorkspaceInfo info;
                        var entryStream = entry.Open();
                        await using (entryStream.ConfigureAwait(false))
                        {
                            info = await _workspaces.CopySavedAsync(savedName, entryStream, cancellationToken).ConfigureAwait(false);
                        }

                        tables = info.Tables.Count;
                        workspace = new WorkspaceItemDto
                        {
                            Name = info.Name,
                            Tables = info.Tables.Select(t => (TableItemDto?)new TableItemDto
                            {
                                Name = t,
                                SourceProfiles = info.SourceOf(t).Profiles.Select(p => (string?)CurrentName(allProfiles, p)).ToList(),
                                UnknownOrigin = info.SourceOf(t).UnknownOrigin,
                            }).ToList(),
                        };
                    }

                    if (scripts.Count > 0)
                    {
                        await WriteJsonAsync(archive, ProjectPackageFormat.ScriptsEntry, new ScriptsFileDto { Scripts = scripts.Select(ToDto).ToList() }, PackageJsonContext.Default.ScriptsFileDto, cancellationToken).ConfigureAwait(false);
                    }

                    if (templates.Count > 0)
                    {
                        await WriteJsonAsync(archive, ProjectPackageFormat.ProfilesEntry, new ProfilesFileDto { Profiles = templates.Select(ToDto).ToList() }, PackageJsonContext.Default.ProfilesFileDto, cancellationToken).ConfigureAwait(false);
                    }

                    if (apis.Count > 0)
                    {
                        await WriteJsonAsync(archive, ProjectPackageFormat.ApisEntry, new ApisFileDto { Apis = apis.Select(ApiTemplates.ToDto).ToList() }, PackageJsonContext.Default.ApisFileDto, cancellationToken).ConfigureAwait(false);
                    }

                    var manifest = new ManifestDto
                    {
                        Format = ProjectPackageFormat.FormatName,
                        FormatVersion = scripts.Any(s => s.Language == ScriptLanguage.Python) ? ProjectPackageFormat.Version : ProjectPackageFormat.VersionWithoutPython,
                        AppVersion = AppVersion,
                        CreatedAt = _time.GetUtcNow(),
                        CreatedBy = request.CreatedBy,
                        Note = request.Note,
                        Workspace = workspace,
                        Scripts = scripts.Count > 0 ? scripts.Select(s => (string?)s.Name).ToList() : null,
                        Profiles = templates.Count > 0 ? templates.Select(p => (string?)p.Name).ToList() : null,
                        Apis = apis.Count > 0 ? apis.Select(a => (string?)a.Name).ToList() : null,
                    };
                    await WriteJsonAsync(archive, ProjectPackageFormat.ManifestEntry, manifest, PackageJsonContext.Default.ManifestDto, cancellationToken).ConfigureAwait(false);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            try
            {
                // The user chose the file in a save dialog, which already asked about replacing it.
                File.Move(temp, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw CoreText.Error(ErrorCode.Usage, ex, "Package.NotWrittenTo", Path.GetFileName(target), ex.Message);
            }

            return new PackageExportResult(target, new FileInfo(target).Length, tables, scripts.Count, templates.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Usage, ex, "Package.NotWritten", ex.Message);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public async Task<PackagePreview> OpenAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var id = Guid.NewGuid();
        _opening[id] = 0;
        CleanUpStale();
        var folder = Path.Combine(_importRoot, id.ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var contents = await PackageReader.ReadAsync(path, Path.Combine(folder, ProjectPackageFormat.WorkspaceEntry), _limits, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<PackageTablePreview> tables = [];
            var saved = await _workspaces.Saved.ListAsync(cancellationToken).ConfigureAwait(false);
            if (contents.WorkspaceFile is { } file)
            {
                IReadOnlyList<WorkspaceTableInfo> actual;
                try
                {
                    actual = await WorkspaceManager.DescribeUntrustedFileAsync(file, ProjectPackageFormat.WorkspaceEntry, cancellationToken).ConfigureAwait(false);
                }
                catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
                {
                    throw PackageReader.Refused(ex.Message, ex);
                }

                tables = actual.Select(t =>
                {
                    var claimed = contents.Tables.FirstOrDefault(c => string.Equals(c.Name, t.Name, StringComparison.OrdinalIgnoreCase));
                    return new PackageTablePreview(
                        t.Name,
                        t.RowCount,
                        claimed?.SourceProfiles?.Select(p => p!).ToList() ?? [],
                        claimed is null || claimed.UnknownOrigin);
                }).ToList();
            }

            var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            var scripts = await _scripts.ListAsync(cancellationToken).ConfigureAwait(false);
            var apis = contents.Profiles.Count + contents.Apis.Count > 0 ? await _apis.ListAsync(cancellationToken).ConfigureAwait(false) : [];

            // Profiles and API sources share one set of names (PLAN 7g).
            bool SharedNameTaken(string name) =>
                profiles.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                || apis.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

            var preview = new PackagePreview
            {
                Id = id,
                FileName = Path.GetFileName(path),
                Bytes = new FileInfo(path).Length,
                AppVersion = contents.AppVersion,
                CreatedAt = contents.CreatedAt,
                CreatedBy = contents.CreatedBy,
                Note = contents.Note,
                WorkspaceName = contents.WorkspaceName,
                WorkspaceNameTaken = contents.WorkspaceName is { } name && saved.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)),
                Tables = tables,
                Scripts = contents.Scripts.Select(s => new PackageScriptPreview(s.Template, scripts.Any(x => string.Equals(x.Name, s.Name, StringComparison.OrdinalIgnoreCase)))).ToList(),
                Profiles = contents.Profiles.Select(p => new PackageProfilePreview(p, SharedNameTaken(p.Name))).ToList(),
                Apis = contents.Apis.Select(a => new PackageApiPreview(a, SharedNameTaken(a.Name))).ToList(),
            };
            _opened[id] = new OpenedPackage(folder, contents);
            return preview;
        }
        catch
        {
            DeleteFolder(folder);
            throw;
        }
        finally
        {
            _opening.TryRemove(id, out _);
        }
    }

    public async Task<PackageImportResult> ImportAsync(Guid packageId, PackageImportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_opened.TryGetValue(packageId, out var opened))
        {
            throw CoreText.Error(ErrorCode.Usage, "Package.NoLongerOpen");
        }

        var contents = opened.Contents;

        // Every name is checked before anything is created: an import never replaces anything.
        if (request.WorkspaceName is { } workspaceName)
        {
            if (contents.WorkspaceFile is null)
            {
                throw CoreText.Error(ErrorCode.Usage, "Package.NoTables");
            }

            SavedWorkspaceStore.RequireName(workspaceName);
            var saved = await _workspaces.Saved.ListAsync(cancellationToken).ConfigureAwait(false);
            if (saved.Any(s => string.Equals(s.Name, workspaceName, StringComparison.OrdinalIgnoreCase)))
            {
                throw CoreText.Error(ErrorCode.Usage, "Package.WorkspaceNameTaken", workspaceName);
            }
        }

        var existingScripts = await _scripts.ListAsync(cancellationToken).ConfigureAwait(false);
        var scripts = Choose(
            request.Scripts,
            contents.Scripts,
            s => s.Name,
            name => existingScripts.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)),
            ScriptValidator.IsValidName,
            "Script",
            ScriptValidator.NameRule);
        var existingProfiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ApiSource> existingApis = request.Profiles.Count + request.Apis.Count > 0 ? await _apis.ListAsync(cancellationToken).ConfigureAwait(false) : [];

        // Profiles and API sources share one set of names (PLAN 7g): each is checked against both.
        bool SharedNameTaken(string name) =>
            existingProfiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            || existingApis.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

        var profiles = Choose(
            request.Profiles,
            contents.Profiles,
            p => p.Name,
            SharedNameTaken,
            ProfileValidator.IsValidName,
            "Profile",
            CoreText.Message("Profile.BadName", ProfileValidator.MaxNameLength));
        var apis = Choose(
            request.Apis,
            contents.Apis,
            a => a.Name,
            name => SharedNameTaken(name) || profiles.Any(p => string.Equals(p.NewName, name, StringComparison.OrdinalIgnoreCase)),
            ProfileValidator.IsValidName,
            "Api",
            CoreText.Message("ApiSource.BadName", ProfileValidator.MaxNameLength));

        string? createdWorkspace = null;
        if (request.WorkspaceName is { } newWorkspace)
        {
            await _workspaces.CreateSavedFromFileAsync(contents.WorkspaceFile!, ProjectPackageFormat.WorkspaceEntry, newWorkspace, cancellationToken).ConfigureAwait(false);
            createdWorkspace = newWorkspace;
        }

        var createdProfiles = new List<string>();
        foreach (var (template, newName) in profiles)
        {
            // Disabled for agents, never writes, and no secret: the user enters credentials and sets it up.
            await _profiles.SaveAsync(
                new Profile
                {
                    Name = newName,
                    Description = template.Description,
                    Kind = template.Kind,
                    ConnectionString = ProfileTemplates.ConnectionString(template),
                    WriteMode = WriteMode.Never,
                    EnabledForAgents = false,
                },
                cancellationToken).ConfigureAwait(false);
            createdProfiles.Add(newName);
        }

        var createdApis = new List<string>();
        foreach (var (template, newName) in apis)
        {
            // A new id, so no secret stored here belongs to it; turned off for agents and
            // never writes until the user sets the secret and turns it on on the APIs page.
            await _apis.SaveAsync(ApiTemplates.ToSource(template, newName), cancellationToken).ConfigureAwait(false);
            createdApis.Add(newName);
        }

        var createdScripts = new List<string>();
        foreach (var (script, newName) in scripts)
        {
            // Unreviewed: hidden from agents and without any pre-approval until the user reviews
            // it on the Scripts page, which is the only way to enable it (PLAN 7e). A Python
            // script keeps its language and is never marked to run without asking (PLAN 7h).
            var template = script.Template;
            await _scripts.SaveAsync(
                new SavedScript
                {
                    Name = newName,
                    Description = template.Description,
                    Language = script.Language,
                    Source = template.Source,
                    Parameters = template.Parameters,
                    AllowWritesWithoutAsking = false,
                    RunWithoutAsking = false,
                    EnabledForAgents = false,
                    NeedsReview = true,
                },
                cancellationToken).ConfigureAwait(false);
            createdScripts.Add(newName);
        }

        return new PackageImportResult(createdWorkspace, createdScripts, createdProfiles) { Apis = createdApis };
    }

    public void Close(Guid packageId)
    {
        if (_opened.TryRemove(packageId, out var opened))
        {
            DeleteFolder(opened.Folder);
        }
    }

    /// <summary>The chosen items with their new names, after checking every name.</summary>
    private static List<(T Item, string NewName)> Choose<T>(
        IReadOnlyDictionary<string, string> chosen,
        IReadOnlyList<T> available,
        Func<T, string> nameOf,
        Func<string, bool> taken,
        Func<string, bool> valid,
        string what,
        string rule)
    {
        var result = new List<(T, string)>();
        var newNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, newName) in chosen)
        {
            var item = available.FirstOrDefault(i => string.Equals(nameOf(i), name, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                throw CoreText.Error(ErrorCode.Usage, $"Package.No{what}InPackage", name);
            }

            if (!valid(newName))
            {
                throw CoreText.Error(ErrorCode.Usage, $"Package.Bad{what}Name", newName, rule);
            }

            if (taken(newName) || !newNames.Add(newName))
            {
                throw CoreText.Error(ErrorCode.Usage, $"Package.{what}NameTaken", newName);
            }

            result.Add((item, newName));
        }

        return result;
    }

    private static string CurrentName(IReadOnlyList<Profile> profiles, SourceProfile source) =>
        profiles.FirstOrDefault(p => p.Id == source.Id)?.Name ?? source.Name;

    private static ScriptDto? ToDto(SavedScript script) => new()
    {
        Name = script.Name,
        Description = script.Description,
        Language = script.Language == ScriptLanguage.JavaScript ? null : script.Language.ToString(),
        Source = script.Source,
        Parameters = script.Parameters.Select(p => (ParameterDto?)new ParameterDto { Name = p.Name, Description = p.Description, Required = p.Required }).ToList(),
    };

    private static ProfileTemplateDto? ToDto(ProfileTemplate template) => new()
    {
        Name = template.Name,
        Description = template.Description,
        Kind = template.Kind.ToString(),
        Host = template.Host,
        Port = template.Port,
        Database = template.Database,
        Username = template.Username,
        Options = template.Options.ToDictionary(o => o.Key, o => (string?)o.Value, StringComparer.Ordinal),
    };

    private static async Task WriteJsonAsync<T>(ZipArchive archive, string name, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        var stream = entry.Open();
        await using (stream.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(stream, value, type, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes folders of packages opened before a crash (not open in this process).</summary>
    private void CleanUpStale()
    {
        if (!Directory.Exists(_importRoot))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(_importRoot))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out var id) || !(_opened.ContainsKey(id) || _opening.ContainsKey(id)))
            {
                DeleteFolder(folder);
            }
        }
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed when the next package is opened.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A hidden .tmp file next to the target.
        }
    }

    private sealed record OpenedPackage(string Folder, PackageContents Contents);
}
