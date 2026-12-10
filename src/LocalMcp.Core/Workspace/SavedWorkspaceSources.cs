using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// The sidecar file <c>&lt;name&gt;.sources.json</c> next to a saved workspace (WP 6B): where each
/// table's rows came from (<see cref="TableSource"/>), written by <c>workspace_save</c>, moved by a
/// rename, deleted with the workspace.
/// </summary>
/// <remarks>
/// It records the size of the DuckDB file it belongs to. A sidecar that is missing, unreadable,
/// of another version or written for a file of another size gives no sources, so every table is
/// of unknown origin: a stale or damaged record can only make a saved workspace less available,
/// never attribute its rows to the wrong profiles. A save deletes the old sidecar before it
/// moves the new file into place and writes the new one after.
/// </remarks>
internal static class SavedWorkspaceSources
{
    public const string Suffix = ".sources.json";

    private const int CurrentVersion = 1;

    /// <summary>Larger sidecars are not read.</summary>
    private const long MaxBytes = 4 * 1024 * 1024;

    /// <summary>The sidecar of the saved workspace file <paramref name="workspaceFile"/>.</summary>
    public static string PathFor(string workspaceFile) =>
        Path.Combine(Path.GetDirectoryName(workspaceFile)!, Path.GetFileNameWithoutExtension(workspaceFile) + Suffix);

    /// <summary>The recorded sources, or an empty list when there is no usable record.</summary>
    public static IReadOnlyList<TableSource> Read(string workspaceFile)
    {
        var path = PathFor(workspaceFile);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes)
            {
                return [];
            }

            var dto = JsonSerializer.Deserialize(File.ReadAllBytes(path), SavedWorkspaceSourcesJsonContext.Default.SourcesFileDto);
            if (dto is null || dto.Version != CurrentVersion || dto.FileBytes != FileLength(workspaceFile) || dto.Tables is null)
            {
                return [];
            }

            var result = new List<TableSource>();
            foreach (var table in dto.Tables)
            {
                if (table?.Table is not { Length: > 0 } name)
                {
                    return [];
                }

                var profiles = new List<SourceProfile>();
                foreach (var profile in table.Profiles ?? [])
                {
                    if (profile is null || profile.Id == Guid.Empty || profile.Name is null)
                    {
                        return [];
                    }

                    profiles.Add(new SourceProfile(profile.Id, profile.Name));
                }

                result.Add(new TableSource(name, profiles, table.UnknownOrigin));
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Writes the sidecar of <paramref name="workspaceFile"/> through a temporary file next to it.</summary>
    public static void Write(string workspaceFile, IReadOnlyList<TableSource> sources)
    {
        var dto = new SourcesFileDto
        {
            Version = CurrentVersion,
            FileBytes = FileLength(workspaceFile),
            Tables = sources.Select(s => (TableDto?)new TableDto
            {
                Table = s.Table,
                Profiles = s.Profiles.Select(p => (ProfileDto?)new ProfileDto { Id = p.Id, Name = p.Name }).ToList(),
                UnknownOrigin = s.UnknownOrigin,
            }).ToList(),
        };

        var path = PathFor(workspaceFile);

        // A leading dot and a .tmp suffix: the start-up clean-up removes it if the write never finishes.
        var temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(dto, SavedWorkspaceSourcesJsonContext.Default.SourcesFileDto));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            Delete(temp);
        }
    }

    /// <summary>Deletes a sidecar (or any file) if it is there.</summary>
    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A sidecar that stays behind no longer matches any file's size.
        }
    }

    private static long FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    internal sealed class SourcesFileDto
    {
        public int Version { get; set; }

        public long FileBytes { get; set; }

        public List<TableDto?>? Tables { get; set; }
    }

    internal sealed class TableDto
    {
        public string? Table { get; set; }

        public List<ProfileDto?>? Profiles { get; set; }

        public bool UnknownOrigin { get; set; }
    }

    internal sealed class ProfileDto
    {
        public Guid Id { get; set; }

        public string? Name { get; set; }
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, MaxDepth = 16)]
[JsonSerializable(typeof(SavedWorkspaceSources.SourcesFileDto))]
internal sealed partial class SavedWorkspaceSourcesJsonContext : JsonSerializerContext;
