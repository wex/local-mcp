using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Packages;
using LocalMcp.Core.Runtime;

namespace LocalMcp.Core.Portable.Export;

/// <summary>What a request means here: every name looked up, every item as the copy gets it.</summary>
internal sealed partial class PortableCopyExporter
{
    /// <summary>The folder of the app-managed Python under the data directory, and what a copy takes from it (PLAN 7h, 7j).</summary>
    internal const string PythonFolder = "python";

    internal const string PythonUvFolder = "uv";
    internal const string PythonUvExecutable = "uv.exe";
    internal const string PythonCPythonFolder = "cpython";
    internal const string PythonInstallRecord = "install.json";
    internal const string PythonCacheFolder = "cache";

    /// <summary>The scripts' environments in uv's cache: tied to this folder's path, made again at the next run, never copied.</summary>
    internal const string PythonEnvironmentsFolder = "environments-v2";

    /// <summary>Paths that only serve to check the text of a project-relative path.</summary>
    private static readonly AppPaths TextPaths = AppPaths.ForPortable(Path.Combine(Path.GetTempPath(), "local-mcp-portable-copy"), StagingMachineId);

    private async Task<CopyPlan> PlanAsync(PortableCopyRequest request, CancellationToken cancellationToken)
    {
        var review = request.StartState == PortableStartState.NeedsReview;
        if (!Enum.IsDefined(request.StartState))
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.StartState, "Unknown start state.");
        }

        // Folders first: a SQLite profile may point into one of them.
        var folders = new List<FolderPlan>();
        if (request.SharedFolders.Count > 0)
        {
            var all = await _folders.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in Distinct(request.SharedFolders))
            {
                var folder = all.FirstOrDefault(f => NamesEqual(f.Name, name))
                    ?? throw CoreText.Error(ErrorCode.Usage, "Portable.NoSharedFolder", name);
                folders.Add(new FolderPlan(review ? Guid.NewGuid() : folder.Id, folder.Name, folder.Access, SourceOf(folder)));
            }
        }

        var profiles = new List<Profile>();
        if (request.Profiles.Count > 0)
        {
            var all = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in Distinct(request.Profiles))
            {
                var profile = all.FirstOrDefault(p => NamesEqual(p.Name, name))
                    ?? throw CoreText.Error(ErrorCode.Usage, "Package.NoProfile", name);
                string connectionString;
                try
                {
                    // Through the package template, so only what a template may carry travels.
                    var template = ProfileTemplates.From(profile, request.IncludeUsernames);
                    if (template.Kind == DatabaseKind.Sqlite)
                    {
                        template = template with { Database = RelativeDatabase(template.Database, folders) };
                    }

                    connectionString = ProfileTemplates.ConnectionString(template);
                }
                catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
                {
                    throw CoreText.Error(ErrorCode.Usage, ex, "Portable.ProfileNotCopied", profile.Name, ex.Message);
                }

                profiles.Add(review
                    ? new Profile
                    {
                        // As an import creates it: no secret belongs to the new id.
                        Name = profile.Name,
                        Description = profile.Description,
                        Kind = profile.Kind,
                        ConnectionString = connectionString,
                        WriteMode = WriteMode.Never,
                        EnabledForAgents = false,
                    }
                    : profile with { ConnectionString = connectionString });
            }
        }

        var apis = new List<ApiSource>();
        if (request.Apis.Count > 0)
        {
            var all = await _apis.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in Distinct(request.Apis))
            {
                var source = all.FirstOrDefault(a => NamesEqual(a.Name, name))
                    ?? throw CoreText.Error(ErrorCode.Usage, "Package.NoApi", name);
                var template = ApiTemplates.From(source, request.IncludeApiHeaders);
                try
                {
                    ApiTemplates.Validate(template);
                }
                catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
                {
                    throw CoreText.Error(ErrorCode.Usage, ex, "Portable.ApiNotCopied", source.Name, ex.Message);
                }

                var copy = ApiTemplates.ToSource(template, source.Name);
                apis.Add(review ? copy : copy with { Id = source.Id, WriteMode = source.WriteMode, EnabledForAgents = source.EnabledForAgents });
            }
        }

        var scripts = new List<SavedScript>();
        foreach (var name in Distinct(request.Scripts))
        {
            var script = await _scripts.FindAsync(name, cancellationToken).ConfigureAwait(false)
                ?? throw CoreText.Error(ErrorCode.Usage, "Package.NoSavedScript", name);
            scripts.Add(review
                ? new SavedScript
                {
                    // As an import creates it: hidden from agents and without any pre-approval until reviewed.
                    Name = script.Name,
                    Description = script.Description,
                    Language = script.Language,
                    Source = script.Source,
                    Parameters = script.Parameters,
                    AllowWritesWithoutAsking = false,
                    RunWithoutAsking = false,
                    EnabledForAgents = false,
                    NeedsReview = true,
                }
                : script);
        }

        var workspaces = new List<SavedWorkspaceInfo>();
        if (request.SavedWorkspaces.Count > 0)
        {
            var all = await _workspaces.Saved.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var name in Distinct(request.SavedWorkspaces))
            {
                var saved = all.FirstOrDefault(w => NamesEqual(w.Name, name))
                    ?? throw CoreText.Error(ErrorCode.Usage, "SavedWorkspace.NotFound", name);
                if (saved.Problem is { } problem)
                {
                    throw CoreText.Error(ErrorCode.Usage, "Package.SavedUnreadable", saved.Name, problem);
                }

                workspaces.Add(saved);
            }
        }

        string? pythonRoot = null;
        if (request.IncludePythonRuntime)
        {
            pythonRoot = Path.Combine(_paths.DataDirectory, PythonFolder);
            if (!File.Exists(Path.Combine(pythonRoot, PythonUvFolder, PythonUvExecutable))
                || !File.Exists(Path.Combine(pythonRoot, PythonInstallRecord))
                || !Directory.Exists(Path.Combine(pythonRoot, PythonCPythonFolder)))
            {
                throw CoreText.Error(ErrorCode.Usage, "Portable.PythonNotInstalled");
            }
        }

        return new CopyPlan(request, profiles, apis, scripts, workspaces, folders, pythonRoot);
    }

    /// <summary>
    /// The final path of a shared folder's content, after the checks a listing makes: the
    /// folder exists and still leads somewhere that may be shared. A name that Windows would
    /// not keep as a folder name under <c>files\</c> is refused.
    /// </summary>
    private string SourceOf(SharedFolder folder)
    {
        // The store's name rule allows a trailing dot and device names such as NUL or COM1.
        if (!ProjectPaths.TryResolve(TextPaths, RelativeFolder(folder.Name), out _) || AgentPathParser.IsReservedDeviceName(folder.Name))
        {
            throw CoreText.Error(ErrorCode.Usage, "Portable.FolderNameNotUsable", folder.Name);
        }

        var path = folder.Path;
        if (ProjectPaths.IsProjectRelative(path) && !ProjectPaths.TryResolve(_paths, path, out path))
        {
            throw CoreText.Error(ErrorCode.Usage, "Portable.FolderMissing", folder.Name);
        }

        if (!Path.IsPathFullyQualified(path) || !FileSystemPaths.TryResolve(path, out var target) || !target.IsDirectory)
        {
            throw CoreText.Error(ErrorCode.Usage, "Portable.FolderMissing", folder.Name);
        }

        // A link can be retargeted after the folder was shared: local-mcp's own folders (the
        // secrets among them) and the other places that may not be shared never go in a copy.
        // The project's own files folder is the one part of the project that may.
        var comparison = FileSystemPaths.PolicyComparison;
        var inProjectFiles = _paths.ProjectFilesDirectory is { } files
            && FileSystemPaths.IsSameOrInside(target.FinalPath, FileSystemPaths.Canonicalize(files), comparison);
        if (!inProjectFiles && _folderRules.CheckLocation(target.FinalPath) is { } reason)
        {
            throw CoreText.Error(ErrorCode.Usage, "Portable.FolderNotCopied", folder.Name, reason);
        }

        return target.FinalPath;
    }

    /// <summary>
    /// The project-relative path (<c>files\&lt;folder&gt;\...</c>) of a SQLite database that is
    /// inside a folder being copied; otherwise <paramref name="dataSource"/> as it is.
    /// </summary>
    private string? RelativeDatabase(string? dataSource, List<FolderPlan> folders)
    {
        if (string.IsNullOrWhiteSpace(dataSource) || folders.Count == 0)
        {
            return dataSource;
        }

        string full;
        if (ProjectPaths.IsProjectRelative(dataSource))
        {
            // This copy is portable and the database is in its own files folder.
            if (!ProjectPaths.TryResolve(_paths, dataSource, out full))
            {
                return dataSource;
            }
        }
        else if (Path.IsPathFullyQualified(dataSource) && !dataSource.StartsWith(@"\\?\", StringComparison.Ordinal) && !dataSource.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            full = dataSource;
        }
        else
        {
            // :memory:, a file: URI or a path relative to the working directory.
            return dataSource;
        }

        string final;
        try
        {
            final = FileSystemPaths.Canonicalize(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return dataSource;
        }

        var comparison = FileSystemPaths.PolicyComparison;
        var folder = folders
            .Where(f => FileSystemPaths.IsSameOrInside(final, f.SourcePath, comparison))
            .OrderByDescending(f => f.SourcePath.Length)
            .FirstOrDefault();
        if (folder is null || final.Length <= folder.SourcePath.Length)
        {
            return dataSource;
        }

        var rest = final[folder.SourcePath.Length..].Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = RelativeFolder(folder.Name) + "\\" + rest.Replace('/', '\\');

        // A name the project's path rule refuses stays as it is: the file would not open either way.
        return ProjectPaths.TryResolve(TextPaths, relative, out _) ? relative : dataSource;
    }

    /// <summary><c>files\&lt;name&gt;</c>: how a copied folder is stored in the copy's settings.</summary>
    internal static string RelativeFolder(string name) => PortableLayout.FilesFolder + "\\" + name;

    private static IEnumerable<string> Distinct(IReadOnlyList<string> names) =>
        names.Where(n => n is not null).Distinct(StringComparer.OrdinalIgnoreCase);

    private static bool NamesEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <param name="Id">The folder's id in the copy.</param>
    /// <param name="SourcePath">The final path of the folder here, links resolved.</param>
    private sealed record FolderPlan(Guid Id, string Name, FolderAccess Access, string SourcePath);

    /// <summary>A checked request. Profiles, APIs and scripts are as the copy's stores get them.</summary>
    /// <param name="PythonRoot">The Python folder to copy from, or null when Python stays out.</param>
    private sealed record CopyPlan(
        PortableCopyRequest Request,
        IReadOnlyList<Profile> Profiles,
        IReadOnlyList<ApiSource> Apis,
        IReadOnlyList<SavedScript> Scripts,
        IReadOnlyList<SavedWorkspaceInfo> SavedWorkspaces,
        IReadOnlyList<FolderPlan> Folders,
        string? PythonRoot);
}
