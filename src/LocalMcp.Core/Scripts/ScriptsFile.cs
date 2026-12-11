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
    /// <summary>
    /// The newest version this app reads. Version 2 (Wave 10) adds <c>language</c> and
    /// <c>runWithoutAsking</c>; a file is written as version 2 only when it holds a Python script
    /// (<see cref="VersionFor"/>), so an older app keeps using a file it would not change and
    /// refuses, rather than rewrites as JavaScript, one with Python scripts.
    /// </summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>The version a file without Python scripts is written as (Wave 3 to 9 read it).</summary>
    public const int JavaScriptOnlySchemaVersion = 1;

    public static int VersionFor(IEnumerable<SavedScript> scripts) =>
        scripts.Any(s => s.Language != ScriptLanguage.JavaScript) ? CurrentSchemaVersion : JavaScriptOnlySchemaVersion;

    public int SchemaVersion { get; set; }

    public List<SavedScriptDto?>? Scripts { get; set; }
}

internal sealed class SavedScriptDto
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary><c>JavaScript</c> or <c>Python</c>; absent in files written before Wave 10, which hold JavaScript.</summary>
    public string? Language { get; set; }

    public string? Source { get; set; }

    public List<ScriptParameterDto?>? Parameters { get; set; }

    public bool AllowWritesWithoutAsking { get; set; }

    /// <summary>Python only (Wave 10); absent in older files, which read as false.</summary>
    public bool RunWithoutAsking { get; set; }

    public bool EnabledForAgents { get; set; } = true;

    /// <summary>Absent in files written before Wave 7, which read as reviewed (false).</summary>
    public bool NeedsReview { get; set; }

    public DateTimeOffset Updated { get; set; }

    public static SavedScriptDto From(SavedScript script) => new()
    {
        Id = script.Id,
        Name = script.Name,
        Description = script.Description,
        Language = script.Language.ToString(),
        Source = script.Source,
        Parameters = script.Parameters.Select(p => (ScriptParameterDto?)ScriptParameterDto.From(p)).ToList(),
        AllowWritesWithoutAsking = script.AllowWritesWithoutAsking,
        RunWithoutAsking = script.RunWithoutAsking,
        EnabledForAgents = script.EnabledForAgents,
        NeedsReview = script.NeedsReview,
        Updated = script.Updated,
    };

    /// <summary>
    /// The language a stored or packaged script names: JavaScript when absent, the enum name
    /// (any case) otherwise; false for anything else.
    /// </summary>
    public static bool TryParseLanguage(string? value, out ScriptLanguage language)
    {
        language = ScriptLanguage.JavaScript;
        if (value is null)
        {
            return true;
        }

        foreach (var known in Enum.GetValues<ScriptLanguage>())
        {
            if (string.Equals(value, known.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                language = known;
                return true;
            }
        }

        return false;
    }

    /// <summary>Converts back, or returns the name of the first missing required field. The language must have been checked (<see cref="TryParseLanguage"/>).</summary>
    public SavedScript? ToScript(out string? missing)
    {
        missing = Id == Guid.Empty ? "id"
            : Name is null ? "name"
            : Source is null ? "source"
            : null;
        if (missing is not null || !TryParseLanguage(Language, out var language))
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
            Language = language,
            Source = Source!,
            Parameters = parameters,
            AllowWritesWithoutAsking = AllowWritesWithoutAsking,
            RunWithoutAsking = RunWithoutAsking,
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
