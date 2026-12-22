using System.Collections.Concurrent;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Packages;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Portable.Export;

/// <summary>
/// <see cref="IPortableCopyExporter"/> (PLAN 7j, "Sharing a copy"): a zip with the running
/// program and a new project made of what the user ticked.
/// </summary>
/// <remarks>
/// <para><b>Nothing is copied wholesale.</b> The new project's settings are built in a staging
/// folder under <c>&lt;data directory&gt;\portable-export</c> by the real stores over
/// <see cref="AppPaths.ForPortable"/>, from the ticked items only, so the files have the stores'
/// own formats and nothing else of this copy's settings can come along: the stores that hold
/// secrets, tokens, grants, tunnel, remote access and HTTP settings and client policies
/// (<see cref="AppPaths.MachineDirectory"/>) are never created here, and neither the activity
/// log, the logs, session workspaces nor the lock file are ever read.</para>
/// <para><b>Start state.</b> <see cref="PortableStartState.NeedsReview"/> writes each item as a
/// <c>.lmcp</c> import creates it (SPEC 9.6); <see cref="PortableStartState.ReadyToUse"/> keeps
/// ids, enabled states, write modes, pre-approvals, the sources of saved workspaces and the
/// Python and workspace settings. Either way a profile's connection string and an API source
/// carry only what a package template may carry (<see cref="ProfileTemplates"/>,
/// <see cref="ApiTemplates"/>).</para>
/// <para><b>Files.</b> A ticked shared folder is copied to <c>project\files\&lt;name&gt;\</c>
/// with the rules of its listing, and shared there by the relative path. The program, the
/// Python runtime and the copied folders are read without following any link
/// (<see cref="PortableTree"/>).</para>
/// </remarks>
internal sealed partial class PortableCopyExporter : IPortableCopyExporter
{
    /// <summary>Folder under the data directory where a copy's project is built.</summary>
    public const string StagingFolderName = "portable-export";

    /// <summary>The machine id of the staging paths. Nothing is ever written under it.</summary>
    private const string StagingMachineId = "export";

    private readonly AppPaths _paths;
    private readonly IProfileStore _profiles;
    private readonly IApiSourceStore _apis;
    private readonly IScriptLibrary _scripts;
    private readonly ISharedFolders _folders;
    private readonly WorkspaceManager _workspaces;
    private readonly IWorkspaceSettings _workspaceSettings;
    private readonly WorkspaceSettingsRules _workspaceRules;
    private readonly IPythonSettings _pythonSettings;
    private readonly IPortableProgramSource _program;
    private readonly TimeProvider _time;
    private readonly SharedFolderRules _folderRules;
    private readonly string _stagingRoot;

    /// <summary>Staging folders in use by this process; the clean-up leaves them alone.</summary>
    private readonly ConcurrentDictionary<string, byte> _staging = new(StringComparer.OrdinalIgnoreCase);

    public PortableCopyExporter(
        AppPaths paths,
        IProfileStore profiles,
        IApiSourceStore apis,
        IScriptLibrary scripts,
        ISharedFolders folders,
        WorkspaceManager workspaces,
        IWorkspaceSettings workspaceSettings,
        WorkspaceSettingsRules workspaceRules,
        IPythonSettings pythonSettings,
        IPortableProgramSource program,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _profiles = profiles;
        _apis = apis;
        _scripts = scripts;
        _folders = folders;
        _workspaces = workspaces;
        _workspaceSettings = workspaceSettings;
        _workspaceRules = workspaceRules;
        _pythonSettings = pythonSettings;
        _program = program;
        _time = time;
        _folderRules = new SharedFolderRules(paths);
        _stagingRoot = Path.Combine(paths.DataDirectory, StagingFolderName);
    }

    public string? UnavailableReason => _program.Find() is null ? CoreText.Message("Portable.DevelopmentBuild") : null;

    public async Task<PortableCopyEstimate> EstimateAsync(PortableCopyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var plan = await PlanAsync(request, cancellationToken).ConfigureAwait(false);
        var program = _program.Find();
        var staging = NewStaging();
        try
        {
            // The settings are small: writing them is the surest way to know their size. The
            // saved workspaces are counted where they are.
            var staged = await StageAsync(plan, staging, withWorkspaces: false, cancellationToken).ConfigureAwait(false);
            return await Task.Run(
                () =>
                {
                    var bytes = new long[4];
                    foreach (var item in Items(program, plan, staged, cancellationToken))
                    {
                        bytes[(int)item.Part] += item.Length;
                    }

                    bytes[(int)CopyPart.Project] += plan.SavedWorkspaces.Sum(w => w.SizeBytes);
                    return new PortableCopyEstimate(bytes[(int)CopyPart.Program], bytes[(int)CopyPart.Project], bytes[(int)CopyPart.Files], bytes[(int)CopyPart.Python]);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Usage, ex, "Portable.NotMeasured", ex.Message);
        }
        finally
        {
            ReleaseStaging(staging);
        }
    }

    public async Task<PortableCopyResult> ExportAsync(
        PortableCopyRequest request,
        string zipPath,
        bool overwrite,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        var program = _program.Find() ?? throw CoreText.Error(ErrorCode.Usage, "Portable.DevelopmentBuild");
        if (!ProjectStore.IsValidName(request.ProjectName?.Trim()))
        {
            throw CoreText.Error(ErrorCode.Usage, "Project.BadName", PortableLayout.MaxNameLength);
        }

        // Everything is looked up and checked before any file is started.
        var plan = await PlanAsync(request, cancellationToken).ConfigureAwait(false);
        var target = CheckTarget(zipPath, overwrite, plan, program);
        CleanUpStale();
        var staging = NewStaging();
        var temp = Path.Combine(Path.GetDirectoryName(target)!, "." + Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var staged = await StageAsync(plan, staging, withWorkspaces: true, cancellationToken).ConfigureAwait(false);
            await Task.Run(() => WriteZipAsync(temp, Items(program, plan, staged, cancellationToken), progress, cancellationToken), cancellationToken).ConfigureAwait(false);
            try
            {
                File.Move(temp, target, overwrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw CoreText.Error(ErrorCode.Usage, ex, "Portable.NotWrittenTo", Path.GetFileName(target), ex.Message);
            }

            return new PortableCopyResult(target, new FileInfo(target).Length)
            {
                Profiles = plan.Profiles.Count,
                Apis = plan.Apis.Count,
                Scripts = plan.Scripts.Count,
                SavedWorkspaces = plan.SavedWorkspaces.Count,
                SharedFolders = plan.Folders.Count,
                PythonRuntime = plan.PythonRoot is not null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Usage, ex, "Portable.NotWritten", ex.Message);
        }
        finally
        {
            TryDelete(temp);
            ReleaseStaging(staging);
        }
    }

    /// <summary>
    /// The full path of the target, after refusing a file that exists (unless
    /// <paramref name="overwrite"/>) and a place inside a folder that goes into the copy or
    /// inside local-mcp's own folders: the copy would be reading itself.
    /// </summary>
    private string CheckTarget(string zipPath, bool overwrite, CopyPlan plan, PortableProgram program)
    {
        string target;
        try
        {
            target = Path.GetFullPath(zipPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw CoreText.Error(ErrorCode.Usage, ex, "Package.ChooseFileInFolder");
        }

        var directory = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(directory) || Path.GetFileName(target).Length == 0)
        {
            throw CoreText.Error(ErrorCode.Usage, "Package.ChooseFileInFolder");
        }

        if (Directory.Exists(target) || (!overwrite && File.Exists(target)))
        {
            throw CoreText.Error(ErrorCode.Usage, "Portable.TargetExists", Path.GetFileName(target));
        }

        // Links on the way are resolved, so a link into one of the folders is refused too.
        var final = Path.Join(FileSystemPaths.Canonicalize(directory), Path.GetFileName(target));
        var comparison = FileSystemPaths.PolicyComparison;
        foreach (var folder in plan.Folders)
        {
            if (FileSystemPaths.IsSameOrInside(final, folder.SourcePath, comparison))
            {
                throw CoreText.Error(ErrorCode.Usage, "Portable.TargetInFolder", folder.Name);
            }
        }

        foreach (var own in new[] { program.ProgramDirectory, _paths.SettingsDirectory, _paths.DataDirectory, _paths.MachineDirectory })
        {
            if (FileSystemPaths.IsSameOrInside(final, FileSystemPaths.Canonicalize(own), comparison))
            {
                throw CoreText.Error(ErrorCode.Usage, "Portable.TargetInOwnFolder");
            }
        }

        return target;
    }

    private string NewStaging()
    {
        var name = Guid.NewGuid().ToString("N");
        _staging[name] = 0;
        return Path.Combine(_stagingRoot, name);
    }

    private void ReleaseStaging(string staging)
    {
        DeleteFolder(staging);
        _staging.TryRemove(Path.GetFileName(staging), out _);
        try
        {
            // The parent goes too once it is empty, so nothing is left behind.
            if (Directory.Exists(_stagingRoot) && !Directory.EnumerateFileSystemEntries(_stagingRoot).Any())
            {
                Directory.Delete(_stagingRoot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another copy is being made, or the folder is open somewhere: it is empty or goes next time.
        }
    }

    /// <summary>Removes staging folders left by a crash (not in use by this process).</summary>
    private void CleanUpStale()
    {
        if (!Directory.Exists(_stagingRoot))
        {
            return;
        }

        try
        {
            foreach (var folder in Directory.EnumerateDirectories(_stagingRoot))
            {
                if (!_staging.ContainsKey(Path.GetFileName(folder)))
                {
                    DeleteFolder(folder);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again when the next copy is made.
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
            // Removed when the next copy is made.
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
            // A .tmp file next to the target.
        }
    }
}
