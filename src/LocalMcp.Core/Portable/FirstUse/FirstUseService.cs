using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Portable.FirstUse;

/// <summary>
/// <see cref="IFirstUse"/> over the project's stores (PLAN 7j, "First use on a computer").
/// </summary>
/// <remarks>
/// <para><b>The answer</b> is <c>first-use.json</c> in <see cref="AppPaths.MachineDirectory"/>
/// (<c>project\machine\&lt;id&gt;</c>), so it is remembered per Windows account and computer and
/// does not exist anywhere else. It holds the time and the choice
/// (<c>{"answered": "...", "choice": "as-is"}</c>; <c>review</c>, or <c>empty</c> for a project
/// that had nothing to ask about). Only its existence is read. It is written last and through a
/// temporary file: when a store fails in the middle of an answer, the app asks again at the next
/// start. An answer only ever turns things off, so answering again after a half-done one is safe.</para>
/// <para><b>Inside the project</b> means a path written relative to the project folder that
/// <see cref="ProjectPaths.TryResolve"/> accepts, or a full path that is inside this project's
/// <c>files\</c> folder right now. Every other shared folder is removed, and every other SQLite
/// profile (except <c>:memory:</c>) is disabled for agents, whichever choice is made: on another
/// computer such a path names something the project's author never saw.</para>
/// <para>Nothing here reads or writes a secret: secrets are in the machine folder, which a
/// first use does not have yet.</para>
/// </remarks>
internal sealed class FirstUseService : IFirstUse
{
    private const string AnsweredProperty = "answered";
    private const string ChoiceProperty = "choice";
    private const string ChoiceAsIs = "as-is";
    private const string ChoiceReview = "review";
    private const string ChoiceEmpty = "empty";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly AppPaths _paths;
    private readonly IProjectStore _project;
    private readonly IProfileStore _profiles;
    private readonly IApiSourceStore _apis;
    private readonly IScriptLibrary _scripts;
    private readonly ISharedFolders _folders;
    private readonly IPythonSettings _python;
    private readonly ISavedWorkspaces _saved;
    private readonly TimeProvider _time;

    public FirstUseService(
        AppPaths paths,
        IProjectStore project,
        IProfileStore profiles,
        IApiSourceStore apis,
        IScriptLibrary scripts,
        ISharedFolders folders,
        IPythonSettings python,
        ISavedWorkspaces saved,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(apis);
        ArgumentNullException.ThrowIfNull(scripts);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(python);
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(time);
        _paths = paths;
        _project = project;
        _profiles = profiles;
        _apis = apis;
        _scripts = scripts;
        _folders = folders;
        _python = python;
        _saved = saved;
        _time = time;
    }

    /// <summary>The answer file of this account on this computer.</summary>
    public string AnswerPath => Path.Combine(_paths.MachineDirectory, PortableLayout.FirstUseFile);

    public async Task<FirstUseSummary?> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!_paths.IsPortable || File.Exists(AnswerPath))
        {
            return null;
        }

        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.IsEmpty)
        {
            // Nothing to ask about, and whatever the user adds from now on is their own.
            await RecordAsync(ChoiceEmpty, cancellationToken).ConfigureAwait(false);
            return null;
        }

        return new FirstUseSummary
        {
            ProjectName = ProjectName(),
            Profiles = state.Profiles.Count,
            Apis = state.Apis.Count,
            JavaScriptScripts = state.Scripts.Count(s => s.Language == ScriptLanguage.JavaScript),
            PythonScripts = state.Scripts.Count(s => s.Language == ScriptLanguage.Python),
            SavedWorkspaces = state.SavedWorkspaces,
            SharedFolders = state.Folders.Count,
            WritesWithoutAsking =
            [
                .. state.Profiles.Where(p => p.WriteMode == WriteMode.Allow).Select(p => p.Name),
                .. state.Apis.Where(a => a.WriteMode == WriteMode.Allow).Select(a => a.Name),
            ],
            ScriptsWithoutAsking = [.. state.Scripts.Where(s => s.AllowWritesWithoutAsking || s.RunWithoutAsking).Select(s => s.Name)],
            PythonOn = state.PythonOn,
            AbsoluteFolders = [.. state.Folders.Where(IsOutsideProject).Select(f => f.Name)],
            AbsoluteSqliteProfiles = [.. state.Profiles.Where(IsOutsideProject).Select(p => p.Name)],
            SecretsToEnter = state.Profiles.Count(p => p.Kind != DatabaseKind.Sqlite) + state.Apis.Count(a => a.Auth.Kind != ApiAuthKind.None),
        };
    }

    public async Task UseAsIsAsync(CancellationToken cancellationToken = default)
    {
        if (!MayAnswer())
        {
            return;
        }

        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        foreach (var profile in state.Profiles.Where(p => p.EnabledForAgents && IsOutsideProject(p)))
        {
            await _profiles.SaveAsync(profile with { EnabledForAgents = false }, cancellationToken).ConfigureAwait(false);
        }

        await RemoveFoldersOutsideProjectAsync(state, cancellationToken).ConfigureAwait(false);
        await RecordAsync(ChoiceAsIs, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReviewFirstAsync(CancellationToken cancellationToken = default)
    {
        if (!MayAnswer())
        {
            return;
        }

        // What ProjectPackageService.ImportAsync leaves (SPEC 9.6), for everything in the project.
        var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (state.PythonOn)
        {
            await _python.SaveAsync(_python.Current with { Enabled = false }, cancellationToken).ConfigureAwait(false);
        }

        foreach (var script in state.Scripts)
        {
            var reviewed = script with { EnabledForAgents = false, NeedsReview = true, AllowWritesWithoutAsking = false, RunWithoutAsking = false };
            if (reviewed != script)
            {
                await _scripts.SaveAsync(reviewed, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var profile in state.Profiles.Where(p => p.EnabledForAgents || p.WriteMode != WriteMode.Never))
        {
            await _profiles.SaveAsync(profile with { EnabledForAgents = false, WriteMode = WriteMode.Never }, cancellationToken).ConfigureAwait(false);
        }

        foreach (var api in state.Apis.Where(a => a.EnabledForAgents || a.WriteMode != WriteMode.Never))
        {
            await _apis.SaveAsync(api with { EnabledForAgents = false, WriteMode = WriteMode.Never }, cancellationToken).ConfigureAwait(false);
        }

        ForgetSavedWorkspaceSources(cancellationToken);
        await RemoveFoldersOutsideProjectAsync(state, cancellationToken).ConfigureAwait(false);
        await RecordAsync(ChoiceReview, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// False when there is nothing to answer: this account has answered here already, so a second
    /// answer changes nothing. An installed copy has no project to answer for.
    /// </summary>
    private bool MayAnswer()
    {
        if (!_paths.IsPortable)
        {
            throw new InvalidOperationException("An installed copy has no project, so there is no first use to answer.");
        }

        return !File.Exists(AnswerPath);
    }

    private async Task<ProjectState> ReadAsync(CancellationToken cancellationToken)
    {
        var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        var apis = await _apis.ListAsync(cancellationToken).ConfigureAwait(false);
        var scripts = await _scripts.ListAsync(cancellationToken).ConfigureAwait(false);
        var folders = await _folders.ListAsync(cancellationToken).ConfigureAwait(false);
        var saved = await _saved.ListAsync(cancellationToken).ConfigureAwait(false);
        return new ProjectState(profiles, apis, scripts, folders, saved.Count, _python.Current.Enabled);
    }

    private string ProjectName() =>
        _project.Current?.Name ?? Path.GetFileName(_paths.PortableRoot) ?? string.Empty;

    private async Task RemoveFoldersOutsideProjectAsync(ProjectState state, CancellationToken cancellationToken)
    {
        foreach (var folder in state.Folders.Where(IsOutsideProject))
        {
            await _folders.RemoveAsync(folder.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes every saved workspace's record of its sources, so each table is of unknown origin
    /// like the tables of an imported package. No session exists yet, so nothing is being saved.
    /// </summary>
    private void ForgetSavedWorkspaceSources(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_saved.Directory))
        {
            return;
        }

        // Every record in the folder, also one whose workspace the listing would skip.
        foreach (var record in Directory.EnumerateFiles(_saved.Directory, "*" + SavedWorkspaceSources.Suffix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.SetAttributes(record, File.GetAttributes(record) & ~FileAttributes.ReadOnly);
                File.Delete(record);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var name = Path.GetFileName(record)[..^SavedWorkspaceSources.Suffix.Length];
                throw CoreText.Error(ErrorCode.Internal, ex, "FirstUse.SourcesNotRemoved", name, ex.Message);
            }
        }
    }

    private async Task RecordAsync(string choice, CancellationToken cancellationToken)
    {
        var answer = new JsonObject
        {
            [AnsweredProperty] = _time.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            [ChoiceProperty] = choice,
        };

        var path = AnswerPath;
        try
        {
            // AtomicFile creates the machine folder: a first use is what makes it.
            await AtomicFile.WriteAllBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(answer.ToJsonString(WriteOptions)), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw CoreText.Error(ErrorCode.Internal, ex, "FirstUse.AnswerNotSaved", path, ex.Message);
        }
    }

    private bool IsOutsideProject(SharedFolder folder) => !IsInsideProject(folder.Path);

    /// <summary>A SQLite profile whose database is a file outside the project's <c>files\</c> folder.</summary>
    private bool IsOutsideProject(Profile profile)
    {
        if (profile.Kind != DatabaseKind.Sqlite)
        {
            return false;
        }

        string dataSource;
        try
        {
            dataSource = new SqliteConnectionStringBuilder(profile.ConnectionString).DataSource;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            // The store refuses such a profile; one that got here is not trusted to be inside.
            return true;
        }

        return !string.Equals(dataSource, ":memory:", StringComparison.Ordinal) && !IsInsideProject(dataSource);
    }

    private bool IsInsideProject(string? path) =>
        ProjectPaths.TryResolve(_paths, path, out _) || ProjectPaths.TryMakeRelative(_paths, path, out _);

    private sealed record ProjectState(
        IReadOnlyList<Profile> Profiles,
        IReadOnlyList<ApiSource> Apis,
        IReadOnlyList<SavedScript> Scripts,
        IReadOnlyList<SharedFolder> Folders,
        int SavedWorkspaces,
        bool PythonOn)
    {
        public bool IsEmpty =>
            Profiles.Count == 0 && Apis.Count == 0 && Scripts.Count == 0 && Folders.Count == 0 && SavedWorkspaces == 0 && !PythonOn;
    }
}
