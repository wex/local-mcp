using System.Text.Json;
using LocalMcp.Core.Apis;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Files;
using LocalMcp.Core.Profiles;
using LocalMcp.Core.Python;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Scripts;
using LocalMcp.Core.Workspace;

namespace LocalMcp.Core.Portable.Export;

/// <summary>Builds the copy's project in a staging folder, through the stores that will read it.</summary>
internal sealed partial class PortableCopyExporter
{
    /// <summary>
    /// Writes <c>project.json</c>, the settings and (with <paramref name="withWorkspaces"/>) the
    /// saved workspaces of the copy under <paramref name="stagingRoot"/>, and returns its paths.
    /// </summary>
    private async Task<AppPaths> StageAsync(CopyPlan plan, string stagingRoot, bool withWorkspaces, CancellationToken cancellationToken)
    {
        var staged = AppPaths.ForPortable(stagingRoot, StagingMachineId);
        Directory.CreateDirectory(staged.SettingsDirectory);

        // An empty project file is completed by the project store: the format and a new id.
        await File.WriteAllBytesAsync(staged.ProjectFilePath!, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        var project = new ProjectStore(staged);
        _ = project.Current;
        var name = plan.Request.ProjectName?.Trim();
        if (ProjectStore.IsValidName(name))
        {
            project.Rename(name!);
        }

        using var profiles = new JsonProfileStore(staged);
        foreach (var profile in plan.Profiles)
        {
            await profiles.SaveAsync(profile, cancellationToken).ConfigureAwait(false);
        }

        if (plan.Apis.Count > 0)
        {
            using var apis = new JsonApiSourceStore(staged, profiles);
            foreach (var api in plan.Apis)
            {
                await apis.SaveAsync(api, cancellationToken).ConfigureAwait(false);
            }
        }

        if (plan.Scripts.Count > 0)
        {
            using var scripts = new JsonScriptLibrary(staged, _time);
            foreach (var script in plan.Scripts)
            {
                await scripts.SaveAsync(script, cancellationToken).ConfigureAwait(false);
            }
        }

        if (plan.Request.StartState == PortableStartState.ReadyToUse)
        {
            // As they are here. A copy that needs review gets none of these files, as after an
            // import into a new project: Python is off and the limits are the defaults.
            using var python = new JsonPythonSettings(staged);
            await python.SaveAsync(_pythonSettings.Current, cancellationToken).ConfigureAwait(false);
            using var workspace = new JsonWorkspaceSettings(staged, _workspaceRules);
            await workspace.SaveAsync(_workspaceSettings.Current, cancellationToken).ConfigureAwait(false);
        }

        if (plan.Folders.Count > 0)
        {
            // In the store's own file shape. Each folder is shared from the copy's files folder,
            // by the path relative to the project, so it is found wherever the copy is unpacked.
            var file = new SharedFoldersFileDto
            {
                SchemaVersion = SharedFoldersFileDto.CurrentSchemaVersion,
                Folders =
                [
                    .. plan.Folders
                        .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(f => (SharedFolderDto?)new SharedFolderDto { Id = f.Id, Name = f.Name, Path = RelativeFolder(f.Name), Access = f.Access }),
                ],
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(file, SharedFoldersJsonContext.Default.SharedFoldersFileDto);
            await AtomicFile.WriteAllBytesAsync(Path.Combine(staged.SettingsDirectory, JsonSharedFolders.FileName), bytes, cancellationToken).ConfigureAwait(false);
        }

        if (withWorkspaces && plan.SavedWorkspaces.Count > 0)
        {
            Directory.CreateDirectory(staged.SavedWorkspacesDirectory);
            foreach (var saved in plan.SavedWorkspaces)
            {
                // Copied under the name's lock, so the file is whole.
                var target = Path.Combine(staged.SavedWorkspacesDirectory, saved.Name + SavedWorkspaceNames.FileExtension);
                SavedWorkspaceInfo info;
                var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                await using (output.ConfigureAwait(false))
                {
                    info = await _workspaces.CopySavedAsync(saved.Name, output, cancellationToken).ConfigureAwait(false);
                }

                // Without the record every table is of unknown origin, as after an import.
                if (plan.Request.StartState == PortableStartState.ReadyToUse && info.Sources.Count > 0)
                {
                    SavedWorkspaceStore.WriteSources(target, info.Sources);
                }
            }
        }

        return staged;
    }
}
