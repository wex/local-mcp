using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalMcp.Core.Packages;

/// <summary>
/// The JSON entries of a project package. Kept apart from the contract types so a change to them
/// never silently changes the format; every field is optional here and checked by
/// <see cref="PackageReader"/>, which refuses what is missing or wrong.
/// </summary>
internal sealed class ManifestDto
{
    public string? Format { get; set; }

    public int FormatVersion { get; set; }

    public string? AppVersion { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public string? CreatedBy { get; set; }

    public string? Note { get; set; }

    public WorkspaceItemDto? Workspace { get; set; }

    public List<string?>? Scripts { get; set; }

    public List<string?>? Profiles { get; set; }
}

internal sealed class WorkspaceItemDto
{
    public string? Name { get; set; }

    public List<TableItemDto?>? Tables { get; set; }
}

internal sealed class TableItemDto
{
    public string? Name { get; set; }

    public List<string?>? SourceProfiles { get; set; }

    public bool UnknownOrigin { get; set; }
}

internal sealed class ScriptsFileDto
{
    public List<ScriptDto?>? Scripts { get; set; }
}

/// <summary>A saved script in a package. There is deliberately no field for approval or enabled state.</summary>
internal sealed class ScriptDto
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// <c>Python</c> for a Python script (Wave 10); absent for JavaScript, so a package without
    /// Python scripts is written exactly as before.
    /// </summary>
    public string? Language { get; set; }

    public string? Source { get; set; }

    public List<ParameterDto?>? Parameters { get; set; }
}

internal sealed class ParameterDto
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    public bool Required { get; set; } = true;
}

internal sealed class ProfilesFileDto
{
    public List<ProfileTemplateDto?>? Profiles { get; set; }
}

/// <summary>A profile template in a package. There is deliberately no field for a password or any other secret.</summary>
internal sealed class ProfileTemplateDto
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    public string? Kind { get; set; }

    public string? Host { get; set; }

    public int? Port { get; set; }

    public string? Database { get; set; }

    public string? Username { get; set; }

    public Dictionary<string, string?>? Options { get; set; }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    MaxDepth = 16,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ManifestDto))]
[JsonSerializable(typeof(ScriptsFileDto))]
[JsonSerializable(typeof(ProfilesFileDto))]
internal sealed partial class PackageJsonContext : JsonSerializerContext;
