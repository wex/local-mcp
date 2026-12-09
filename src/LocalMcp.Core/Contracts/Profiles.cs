namespace LocalMcp.Core.Contracts;

/// <summary>Database kinds supported in the baseline (SPEC 3).</summary>
public enum DatabaseKind
{
    PostgreSql,
    MySql,
    Sqlite,
}

/// <summary>What a profile allows for writing statements (SPEC 7.2).</summary>
public enum WriteMode
{
    /// <summary>Writes fail with <see cref="ErrorCode.WriteNotAllowed"/>. The default.</summary>
    Never,

    /// <summary>Every write waits for the user's approval in the app.</summary>
    Ask,

    /// <summary>Writes run without asking.</summary>
    Allow,
}

/// <summary>
/// Limits for results that go to the model's context (SPEC 6). A profile stores ceilings;
/// a tool call may only lower them (<see cref="LowerTo"/>).
/// </summary>
public sealed record QueryLimits(int MaxRows, long MaxBytes, TimeSpan Timeout)
{
    public static QueryLimits Default { get; } = new(500, 32 * 1024, TimeSpan.FromSeconds(30));

    /// <summary>
    /// Returns these limits lowered to whatever <paramref name="requested"/> asks for.
    /// A requested value above the ceiling is ignored (the ceiling wins); a non-positive
    /// value is ignored too. Null fields in the request keep the ceiling.
    /// </summary>
    public QueryLimits LowerTo(RequestedLimits? requested)
    {
        if (requested is null)
        {
            return this;
        }

        return new QueryLimits(
            requested.MaxRows is > 0 and var r && r < MaxRows ? r : MaxRows,
            requested.MaxBytes is > 0 and var b && b < MaxBytes ? b : MaxBytes,
            requested.Timeout is { } t && t > TimeSpan.Zero && t < Timeout ? t : Timeout);
    }
}

/// <summary>Limits a tool call asks for. Every field is optional; see <see cref="QueryLimits.LowerTo"/>.</summary>
public sealed record RequestedLimits(int? MaxRows = null, long? MaxBytes = null, TimeSpan? Timeout = null);

/// <summary>Limits for streaming rows into the workspace (SPEC 9.2). Null MaxRows means unlimited.</summary>
public sealed record LoadLimits(long? MaxRows, long MaxBytes, TimeSpan Timeout)
{
    public static LoadLimits Default { get; } = new(null, 10L * 1024 * 1024 * 1024, TimeSpan.FromMinutes(60));

    /// <summary>Same rule as <see cref="QueryLimits.LowerTo"/>: a request can only lower a limit.</summary>
    public LoadLimits LowerTo(RequestedLoadLimits? requested)
    {
        if (requested is null)
        {
            return this;
        }

        long? rows = requested.MaxRows is > 0 and var r && (MaxRows is null || r < MaxRows) ? r : MaxRows;
        return new LoadLimits(
            rows,
            requested.MaxBytes is > 0 and var b && b < MaxBytes ? b : MaxBytes,
            requested.Timeout is { } t && t > TimeSpan.Zero && t < Timeout ? t : Timeout);
    }
}

/// <summary>
/// A data source, created and edited only by the user in the app (SPEC 8.1).
/// </summary>
/// <remarks>
/// <para><see cref="ConnectionString"/> is in the driver's native syntax (Npgsql,
/// MySqlConnector or Microsoft.Data.Sqlite) and <b>never contains a password</b>; the
/// password lives in <see cref="ISecretStore"/> under <see cref="Id"/>. The profile store
/// rejects a connection string that contains one.</para>
/// <para>Agents see only <see cref="Name"/>, <see cref="Description"/>, <see cref="Kind"/>,
/// <see cref="WriteMode"/> and the limits, never the connection string.</para>
/// </remarks>
public sealed record Profile
{
    /// <summary>Stable identity; secrets are keyed by it so that renaming keeps the secret.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Unique, case-insensitive. [A-Za-z0-9._-], 1-64 characters.</summary>
    public required string Name { get; init; }

    /// <summary>Free text written by the user; shown to agents by <c>list_profiles</c>.</summary>
    public string Description { get; init; } = string.Empty;

    public required DatabaseKind Kind { get; init; }

    /// <summary>Driver-native connection string without a password.</summary>
    public required string ConnectionString { get; init; }

    public WriteMode WriteMode { get; init; } = WriteMode.Never;

    public QueryLimits QueryCeiling { get; init; } = QueryLimits.Default;

    public LoadLimits LoadCeiling { get; init; } = LoadLimits.Default;

    /// <summary>When false, the profile is invisible to agents and tools fail with <see cref="ErrorCode.UnknownProfile"/>.</summary>
    public bool EnabledForAgents { get; init; } = true;

    /// <summary>Leaves <see cref="ConnectionString"/> out of <c>ToString()</c>, so it never reaches a log.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Id = {Id}, Name = {Name}, Kind = {Kind}, WriteMode = {WriteMode}, EnabledForAgents = {EnabledForAgents}");
        return true;
    }
}
