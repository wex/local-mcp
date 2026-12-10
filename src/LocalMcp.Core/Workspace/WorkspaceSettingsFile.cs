using System.Text.Json;
using System.Text.Json.Serialization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// What the settings page shows about the stored workspace settings, next to
/// <see cref="IWorkspaceSettings"/>. Implemented by the JSON store; a fake settings object
/// need not implement it.
/// </summary>
public interface IWorkspaceSettingsFile
{
    /// <summary>Full path of the settings file.</summary>
    string FilePath { get; }

    /// <summary>
    /// Why the file is not in use (unreadable, not valid JSON, written by a newer version,
    /// invalid values), or null. While set, <see cref="IWorkspaceSettings.Current"/> holds the
    /// defaults and the file is left unchanged.
    /// </summary>
    string? Problem { get; }

    /// <summary>Values lowered to fit this computer when the file was read, or null.</summary>
    string? Adjustment { get; }
}

/// <summary>
/// On-disk shape of <c>workspace-settings.json</c>. Separate from <see cref="WorkspaceOptions"/>
/// so a change to the contract never silently changes the file format. Missing values take
/// the defaults.
/// </summary>
internal sealed class WorkspaceSettingsDto
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; }

    public long? MemoryLimitBytes { get; set; }

    public int? Threads { get; set; }

    public long? MaxBytesPerWorkspace { get; set; }

    public long? MaxBytesSavedWorkspaces { get; set; }

    public WorkspaceQueryLimitsDto? QueryLimits { get; set; }

    public TimeSpan? FileTimeout { get; set; }

    public static WorkspaceSettingsDto From(WorkspaceOptions options) => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        MemoryLimitBytes = options.MemoryLimitBytes,
        Threads = options.Threads,
        MaxBytesPerWorkspace = options.MaxBytesPerWorkspace,
        MaxBytesSavedWorkspaces = options.MaxBytesSavedWorkspaces,
        QueryLimits = new WorkspaceQueryLimitsDto
        {
            MaxRows = options.QueryLimits.MaxRows,
            MaxBytes = options.QueryLimits.MaxBytes,
            Timeout = options.QueryLimits.Timeout,
        },
        FileTimeout = options.FileTimeout,
    };

    public WorkspaceOptions ToOptions(WorkspaceOptions defaults)
    {
        var limits = defaults.QueryLimits;
        if (QueryLimits is { } q)
        {
            limits = new QueryLimits(q.MaxRows ?? limits.MaxRows, q.MaxBytes ?? limits.MaxBytes, q.Timeout ?? limits.Timeout);
        }

        return defaults with
        {
            MemoryLimitBytes = MemoryLimitBytes ?? defaults.MemoryLimitBytes,
            Threads = Threads ?? defaults.Threads,
            MaxBytesPerWorkspace = MaxBytesPerWorkspace ?? defaults.MaxBytesPerWorkspace,
            MaxBytesSavedWorkspaces = MaxBytesSavedWorkspaces ?? defaults.MaxBytesSavedWorkspaces,
            QueryLimits = limits,
            FileTimeout = FileTimeout ?? defaults.FileTimeout,
        };
    }
}

internal sealed class WorkspaceQueryLimitsDto
{
    public int? MaxRows { get; set; }

    public long? MaxBytes { get; set; }

    public TimeSpan? Timeout { get; set; }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(WorkspaceSettingsDto))]
internal sealed partial class WorkspaceSettingsJsonContext : JsonSerializerContext;
