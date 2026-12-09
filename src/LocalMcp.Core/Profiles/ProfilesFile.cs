using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Profiles;

/// <summary>
/// On-disk shape of <c>profiles.json</c>. Kept separate from <see cref="Profile"/> so that a
/// change to the contract type never silently changes the file format; bump
/// <see cref="CurrentSchemaVersion"/> and migrate instead.
/// </summary>
internal sealed class ProfilesFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public List<ProfileDto>? Profiles { get; set; }
}

internal sealed class ProfileDto
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    public DatabaseKind? Kind { get; set; }

    public string? ConnectionString { get; set; }

    public WriteMode WriteMode { get; set; } = WriteMode.Never;

    public QueryLimitsDto? QueryCeiling { get; set; }

    public LoadLimitsDto? LoadCeiling { get; set; }

    public bool EnabledForAgents { get; set; } = true;

    public static ProfileDto From(Profile profile) => new()
    {
        Id = profile.Id,
        Name = profile.Name,
        Description = profile.Description,
        Kind = profile.Kind,
        ConnectionString = profile.ConnectionString,
        WriteMode = profile.WriteMode,
        QueryCeiling = new QueryLimitsDto
        {
            MaxRows = profile.QueryCeiling.MaxRows,
            MaxBytes = profile.QueryCeiling.MaxBytes,
            Timeout = profile.QueryCeiling.Timeout,
        },
        LoadCeiling = new LoadLimitsDto
        {
            MaxRows = profile.LoadCeiling.MaxRows,
            MaxBytes = profile.LoadCeiling.MaxBytes,
            Timeout = profile.LoadCeiling.Timeout,
        },
        EnabledForAgents = profile.EnabledForAgents,
    };

    /// <summary>Converts back, or returns the name of the first missing required field.</summary>
    public Profile? ToProfile(out string? missing)
    {
        missing = Id == Guid.Empty ? "id"
            : Name is null ? "name"
            : Kind is null ? "kind"
            : ConnectionString is null ? "connectionString"
            : null;
        if (missing is not null)
        {
            return null;
        }

        return new Profile
        {
            Id = Id,
            Name = Name!,
            Description = Description ?? string.Empty,
            Kind = Kind!.Value,
            ConnectionString = ConnectionString!,
            WriteMode = WriteMode,
            QueryCeiling = QueryCeiling is { } q ? new QueryLimits(q.MaxRows, q.MaxBytes, q.Timeout) : QueryLimits.Default,
            LoadCeiling = LoadCeiling is { } l ? new LoadLimits(l.MaxRows, l.MaxBytes, l.Timeout) : LoadLimits.Default,
            EnabledForAgents = EnabledForAgents,
        };
    }
}

internal sealed class QueryLimitsDto
{
    public int MaxRows { get; set; }

    public long MaxBytes { get; set; }

    public TimeSpan Timeout { get; set; }
}

internal sealed class LoadLimitsDto
{
    public long? MaxRows { get; set; }

    public long MaxBytes { get; set; }

    public TimeSpan Timeout { get; set; }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ProfilesFileDto))]
internal sealed partial class ProfilesJsonContext : JsonSerializerContext;
