using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

/// <summary>
/// On-disk shape of <c>api-sources.json</c>. Kept apart from <see cref="ApiSource"/> so that a
/// change to the contract type never silently changes the file format; bump
/// <see cref="CurrentSchemaVersion"/> and migrate instead.
/// </summary>
internal sealed class ApiSourcesFileDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public List<ApiSourceDto?>? Sources { get; set; }
}

internal sealed class ApiSourceDto
{
    public Guid Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    public ApiKind? Kind { get; set; }

    public string? BaseUrl { get; set; }

    public ApiAuthDto? Auth { get; set; }

    public List<string>? AllowedPaths { get; set; }

    public List<string>? ReadPostPaths { get; set; }

    public Dictionary<string, string>? DefaultHeaders { get; set; }

    public List<string>? AllowedRequestHeaders { get; set; }

    public string? OpenApiUrl { get; set; }

    public WriteMode WriteMode { get; set; } = WriteMode.Never;

    public ApiLimitsDto? ResponseCeiling { get; set; }

    public ApiLoadLimitsDto? LoadCeiling { get; set; }

    public int? RequestsPerMinute { get; set; }

    public bool EnabledForAgents { get; set; } = true;

    public static ApiSourceDto From(ApiSource source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Description = source.Description,
        Kind = source.Kind,
        BaseUrl = source.BaseUrl,
        Auth = new ApiAuthDto
        {
            Kind = source.Auth.Kind,
            Name = source.Auth.Name,
            UserName = source.Auth.UserName,
            TokenUrl = source.Auth.TokenUrl,
            Scope = source.Auth.Scope,
            Audience = source.Auth.Audience,
        },
        AllowedPaths = [.. source.AllowedPaths],
        ReadPostPaths = [.. source.ReadPostPaths],
        DefaultHeaders = new Dictionary<string, string>(source.DefaultHeaders, StringComparer.Ordinal),
        AllowedRequestHeaders = [.. source.AllowedRequestHeaders],
        OpenApiUrl = source.OpenApiUrl,
        WriteMode = source.WriteMode,
        ResponseCeiling = new ApiLimitsDto { MaxBytes = source.ResponseCeiling.MaxBytes, Timeout = source.ResponseCeiling.Timeout },
        LoadCeiling = new ApiLoadLimitsDto
        {
            MaxRows = source.LoadCeiling.MaxRows,
            MaxBytes = source.LoadCeiling.MaxBytes,
            Timeout = source.LoadCeiling.Timeout,
        },
        RequestsPerMinute = source.RequestsPerMinute,
        EnabledForAgents = source.EnabledForAgents,
    };

    /// <summary>Converts back, or returns the name of the first missing required field.</summary>
    public ApiSource? ToSource(out string? missing)
    {
        missing = Id == Guid.Empty ? "id"
            : Name is null ? "name"
            : Kind is null ? "kind"
            : BaseUrl is null ? "baseUrl"
            : null;
        if (missing is not null)
        {
            return null;
        }

        return new ApiSource
        {
            Id = Id,
            Name = Name!,
            Description = Description ?? string.Empty,
            Kind = Kind!.Value,
            BaseUrl = BaseUrl!,
            Auth = Auth is { } a
                ? new ApiAuth { Kind = a.Kind, Name = a.Name, UserName = a.UserName, TokenUrl = a.TokenUrl, Scope = a.Scope, Audience = a.Audience }
                : new ApiAuth(),
            AllowedPaths = AllowedPaths ?? [],
            ReadPostPaths = ReadPostPaths ?? [],
            DefaultHeaders = DefaultHeaders ?? new Dictionary<string, string>(),
            AllowedRequestHeaders = AllowedRequestHeaders ?? [],
            OpenApiUrl = OpenApiUrl,
            WriteMode = WriteMode,
            ResponseCeiling = ResponseCeiling is { } r ? new ApiLimits(r.MaxBytes, r.Timeout) : ApiLimits.Default,
            LoadCeiling = LoadCeiling is { } l ? new LoadLimits(l.MaxRows, l.MaxBytes, l.Timeout) : LoadLimits.Default,
            RequestsPerMinute = RequestsPerMinute ?? 60,
            EnabledForAgents = EnabledForAgents,
        };
    }
}

internal sealed class ApiAuthDto
{
    public ApiAuthKind Kind { get; set; } = ApiAuthKind.None;

    public string? Name { get; set; }

    public string? UserName { get; set; }

    public string? TokenUrl { get; set; }

    public string? Scope { get; set; }

    public string? Audience { get; set; }
}

internal sealed class ApiLimitsDto
{
    public long MaxBytes { get; set; }

    public TimeSpan Timeout { get; set; }
}

internal sealed class ApiLoadLimitsDto
{
    public long? MaxRows { get; set; }

    public long MaxBytes { get; set; }

    public TimeSpan Timeout { get; set; }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(ApiSourcesFileDto))]
internal sealed partial class ApiSourcesJsonContext : JsonSerializerContext;
