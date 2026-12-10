using LocalMcp.Core.Contracts;
using LocalMcp.Server.Approval;

namespace LocalMcp.Server.Policy;

/// <summary>
/// What one session may do at the moment it is asked: unrestricted for local sessions (pipe,
/// local HTTP), the client's <see cref="ClientPolicy"/> for remote ones (decision 0001, 4.6).
/// Get a fresh one from <see cref="ClientPolicies.For(Sessions.ClientSession)"/> for every call,
/// so a changed policy applies at the next call.
/// </summary>
internal sealed class SessionPolicy
{
    /// <summary>Same text as the query pipeline and the workspace loader give for a missing profile.</summary>
    internal static string UnknownProfileMessage(string? name) =>
        $"Unknown profile '{name}'. Call list_profiles to see the available profiles.";

    internal const string WritesRefused =
        "This client is connected remotely, and remote clients may not change data: db_exec and writes from scripts are refused. Use db_query and the workspace tools to read and analyse.";

    internal const string FolderWriteRefused =
        "This client is connected remotely, and remote clients may not write files to the user's shared folders. Keep results in the workspace, or save it by name with workspace_save.";

    internal const string FolderReadRefused =
        "This client is connected remotely and is not allowed to read the user's shared folders. Only the user can allow it, in the local-mcp app.";

    internal const string ToolRefused = "This tool is not available to remote clients.";

    internal const string ApisRefused =
        "This client is connected remotely and is not allowed to use any of the user's APIs. Only the user can allow APIs for it, in the local-mcp app.";

    internal const string ApiWritesRefused =
        "This client is connected remotely, and remote clients may not change data: api_request, GraphQL mutations and writes from scripts are refused. Use api_get, GraphQL queries and the workspace tools to read and analyse.";

    /// <summary>The <see cref="ErrorCode.UnknownApi"/> text: the same for a missing, disabled or hidden API, so a hidden one is not revealed.</summary>
    internal static string UnknownApiMessage(string? name) =>
        $"There is no API named '{name}' available to agents. Call list_apis to see the available APIs.";

    private SessionPolicy(ClientPolicy? remote)
    {
        Remote = remote;
    }

    /// <summary>A local session: nothing beyond the profile rules that apply to every client.</summary>
    public static SessionPolicy Unrestricted { get; } = new(null);

    /// <summary>The remote client's policy; null for a local session.</summary>
    public ClientPolicy? Remote { get; }

    public bool IsRemote => Remote is not null;

    /// <summary>The per-call time cap of a remote client, or null.</summary>
    public TimeSpan? CallTimeout => Remote?.Timeout is { } timeout && timeout > TimeSpan.Zero ? timeout : null;

    public static SessionPolicy ForRemote(ClientPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return new SessionPolicy(policy);
    }

    /// <summary>Whether the session may see and call <paramref name="tool"/> (<see cref="RemoteToolRules"/>).</summary>
    public bool AllowsTool(string tool) => Remote is not { } policy || RemoteToolRules.For(tool) switch
    {
        RemoteToolRule.Always => true,
        RemoteToolRule.Writes => policy.AllowWrites,
        RemoteToolRule.ReadSharedFolders => policy.ReadSharedFolders,
        RemoteToolRule.Apis => policy.AllowedApis.Count > 0,
        RemoteToolRule.ApiWrites => policy.AllowedApis.Count > 0 && policy.AllowWrites,
        _ => false,
    };

    /// <summary>The <see cref="ErrorCode.NotAllowedForClient"/> error for calling <paramref name="tool"/>, or null when <see cref="AllowsTool"/>.</summary>
    public LocalMcpException? Refusal(string tool) => AllowsTool(tool)
        ? null
        : NotAllowed(RemoteToolRules.For(tool) switch
        {
            RemoteToolRule.Writes => WritesRefused,
            RemoteToolRule.ReadSharedFolders => FolderReadRefused,
            RemoteToolRule.Apis => ApisRefused,
            RemoteToolRule.ApiWrites when Remote is { AllowedApis.Count: > 0 } => ApiWritesRefused,
            RemoteToolRule.ApiWrites => ApisRefused,
            _ when tool == Tools.Workspace.WorkspaceExportTool.Name => FolderWriteRefused,
            _ => ToolRefused,
        });

    /// <summary>Whether the session may see and use the profile named <paramref name="name"/>.</summary>
    public bool AllowsProfile(string? name) =>
        Remote is not { } policy || (!string.IsNullOrWhiteSpace(name) && policy.AllowsProfile(name));

    /// <summary>Whether the session may see and use the API source named <paramref name="name"/> (PLAN 7g).</summary>
    public bool AllowsApi(string? name) =>
        Remote is not { } policy || (!string.IsNullOrWhiteSpace(name) && policy.AllowsApi(name));

    /// <summary>
    /// For calls that go to the query pipeline or the workspace loader: a profile outside the
    /// policy fails exactly as a missing one would there, so its existence is not revealed.
    /// Call it at the point where the pipeline would resolve the profile.
    /// </summary>
    public void CheckProfile(string? name)
    {
        if (!AllowsProfile(name))
        {
            throw new LocalMcpException(ErrorCode.UnknownProfile, UnknownProfileMessage(name));
        }
    }

    /// <summary>
    /// For writes and a script's <c>open()</c>, which resolve the profile through the
    /// <see cref="WriteGate"/>'s rules: fails exactly as a missing profile does there.
    /// </summary>
    public void CheckProfileAsGate(string name)
    {
        if (!AllowsProfile(name))
        {
            throw WriteGate.UnknownProfile(name);
        }
    }

    /// <summary>Throws <see cref="ErrorCode.NotAllowedForClient"/> for a remote client without writes.</summary>
    public void CheckWrites()
    {
        if (Remote is { AllowWrites: false })
        {
            throw NotAllowed(WritesRefused);
        }
    }

    /// <summary>Throws <see cref="ErrorCode.NotAllowedForClient"/> for a remote client without writes, worded for API writes.</summary>
    public void CheckApiWrites()
    {
        if (Remote is { AllowWrites: false })
        {
            throw NotAllowed(ApiWritesRefused);
        }
    }

    /// <summary>Throws <see cref="ErrorCode.NotAllowedForClient"/> for a remote client that may not read shared folders.</summary>
    public void CheckReadSharedFolders()
    {
        if (Remote is { ReadSharedFolders: false })
        {
            throw NotAllowed(FolderReadRefused);
        }
    }

    /// <summary>Throws <see cref="ErrorCode.NotAllowedForClient"/> for every remote client.</summary>
    public void CheckWriteSharedFolders()
    {
        if (IsRemote)
        {
            throw NotAllowed(FolderWriteRefused);
        }
    }

    /// <summary>The write mode as this session meets it: none without writes, and <c>allow</c> asks for remote clients.</summary>
    public WriteMode EffectiveWriteMode(WriteMode mode) => Remote switch
    {
        null => mode,
        { AllowWrites: false } => WriteMode.Never,
        _ => mode == WriteMode.Allow ? WriteMode.Ask : mode,
    };

    /// <summary>A query's requested limits with the client's caps applied: the stricter value wins.</summary>
    public RequestedLimits? Cap(RequestedLimits? requested)
    {
        if (Remote is not { } policy || (policy.MaxRows is null && policy.MaxBytes is null && CallTimeout is null))
        {
            return requested;
        }

        return new RequestedLimits(
            Min(requested?.MaxRows, policy.MaxRows),
            Min(requested?.MaxBytes, policy.MaxBytes),
            Min(requested?.Timeout, CallTimeout));
    }

    /// <summary>A load's requested limits with the client's caps applied: the stricter value wins.</summary>
    public RequestedLoadLimits? Cap(RequestedLoadLimits? requested)
    {
        if (Remote is not { } policy || (policy.MaxRows is null && policy.MaxBytes is null && CallTimeout is null))
        {
            return requested;
        }

        return new RequestedLoadLimits(
            Min(requested?.MaxRows, policy.MaxRows),
            Min(requested?.MaxBytes, policy.MaxBytes),
            Min(requested?.Timeout, CallTimeout));
    }

    /// <summary>
    /// An API call's limits with the client's caps applied: the size cap lowers the byte limit and
    /// the time cap the timeout; the stricter value wins.
    /// </summary>
    public ApiLimits Cap(ApiLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (Remote is not { } policy)
        {
            return limits;
        }

        return limits.LowerTo(new RequestedLimits(MaxBytes: policy.MaxBytes, Timeout: CallTimeout));
    }

    /// <summary>A profile's query ceiling as this session meets it (for <c>list_profiles</c>).</summary>
    public QueryLimits Cap(QueryLimits ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        return ceiling.LowerTo(Cap((RequestedLimits?)null));
    }

    /// <summary>A script run's limits with the client's caps: the timeout, and the result size for the output and console.</summary>
    public ScriptLimits Cap(ScriptLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (Remote is not { } policy)
        {
            return limits;
        }

        var maxBytes = policy.MaxBytes is { } bytes ? (int)Math.Min(bytes, int.MaxValue) : int.MaxValue;
        return limits with
        {
            Timeout = CallTimeout is { } timeout && timeout < limits.Timeout ? timeout : limits.Timeout,
            MaxOutputBytes = Math.Min(limits.MaxOutputBytes, maxBytes),
            MaxConsoleBytes = Math.Min(limits.MaxConsoleBytes, maxBytes),
        };
    }

    private static LocalMcpException NotAllowed(string message) => new(ErrorCode.NotAllowedForClient, message);

    private static int? Min(int? requested, int? cap) =>
        requested is > 0 and var r && (cap is null || r < cap) ? r : cap;

    private static long? Min(long? requested, long? cap) =>
        requested is > 0 and var r && (cap is null || r < cap) ? r : cap;

    private static long? Min(long? requested, int? cap) => Min(requested, (long?)cap);

    private static TimeSpan? Min(TimeSpan? requested, TimeSpan? cap) =>
        requested is { } r && r > TimeSpan.Zero && (cap is null || r < cap) ? r : cap;
}
