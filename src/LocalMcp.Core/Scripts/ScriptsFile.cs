using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Scripts;

/// <summary>
/// On-disk shape of <c>scripts.json</c>. Kept separate from <see cref="SavedScript"/> so that a
/// change to the contract type never silently changes the file format; bump
/// <see cref="CurrentSchemaVersion"/> and migrate instead.
/// </summary>
internal sealed class ScriptsFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public List<SavedScriptDto?>? Scripts { get; set; }
}

internal sealed class SavedScriptDto
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    public string? Source { get; set; }

    public List<ScriptParameterDto?>? Parameters { get; set; }

    public bool AllowWritesWithoutAsking { get; set; }

    public bool EnabledForAgents { get; set; } = true;

    /// <summary>Absent in files written before Wave 7, which read as reviewed (false).</summary>
    public bool NeedsReview { get; set; }

    public DateTimeOffset Updated { get; set; }

    public static SavedScriptDto From(SavedScript script) => new()
    {
        Id = script.Id,
        Name = script.Name,
        Description = script.Description,
        Source = script.Source,
        Parameters = script.Parameters.Select(p => (ScriptParameterDto?)ScriptParameterDto.From(p)).ToList(),
        AllowWritesWithoutAsking = script.AllowWritesWithoutAsking,
        EnabledForAgents = script.EnabledForAgents,
        NeedsReview = script.NeedsReview,
        Updated = script.Updated,
    };

    /// <summary>Converts back, or returns the name of the first missing required field.</summary>
    public SavedScript? ToScript(out string? missing)
    {
        missing = Id == Guid.Empty ? "id"
            : Name is null ? "name"
            : Source is null ? "source"
            : null;
        if (missing is not null)
        {
            return null;
        }

        var parameters = new List<ScriptParameter>();
        foreach (var p in Parameters ?? [])
        {
            if (p?.Name is null)
            {
                missing = "parameters[].name";
                return null;
            }

            parameters.Add(new ScriptParameter(p.Name, p.Description ?? string.Empty, p.Required));
        }

        return new SavedScript
        {
            Id = Id,
            Name = Name!,
            Description = Description ?? string.Empty,
            Source = Source!,
            Parameters = parameters,
            AllowWritesWithoutAsking = AllowWritesWithoutAsking,
            EnabledForAgents = EnabledForAgents,
            NeedsReview = NeedsReview,
            Updated = Updated,
        };
    }
}

internal sealed class ScriptParameterDto
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    public bool Required { get; set; } = true;

    public static ScriptParameterDto From(ScriptParameter parameter) => new()
    {
        Name = parameter.Name,
        Description = parameter.Description,
        Required = parameter.Required,
    };
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ScriptsFileDto))]
internal sealed partial class ScriptsJsonContext : JsonSerializerContext;
