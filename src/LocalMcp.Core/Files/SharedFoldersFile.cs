using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Files;

/// <summary>
/// On-disk shape of <c>shared-folders.json</c>. Separate from <see cref="SharedFolder"/> so a
/// change to the contract never silently changes the file format; bump
/// <see cref="CurrentSchemaVersion"/> and migrate instead.
/// </summary>
internal sealed class SharedFoldersFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public List<SharedFolderDto?>? Folders { get; set; }
}

internal sealed class SharedFolderDto
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public string? Path { get; set; }

    public FolderAccess? Access { get; set; }

    public static SharedFolderDto From(SharedFolder folder) => new()
    {
        Id = folder.Id,
        Name = folder.Name,
        Path = folder.Path,
        Access = folder.Access,
    };

    /// <summary>Converts back, or returns the name of the first missing required field.</summary>
    public SharedFolder? ToFolder(out string? missing)
    {
        missing = Id == Guid.Empty ? "id"
            : Name is null ? "name"
            : Path is null ? "path"
            : Access is null ? "access"
            : null;
        return missing is null
            ? new SharedFolder { Id = Id, Name = Name!, Path = Path!, Access = Access!.Value }
            : null;
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(SharedFoldersFileDto))]
internal sealed partial class SharedFoldersJsonContext : JsonSerializerContext;
