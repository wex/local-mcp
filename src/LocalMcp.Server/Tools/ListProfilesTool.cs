using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

[McpServerToolType]
internal static class ListProfilesTool
{
    public const string Name = "list_profiles";

    [McpServerTool(Name = Name, Title = "List database profiles", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the databases (profiles) you can use. Call this first. For each profile you get its name (pass it as
        'profile' to the other tools), its database kind (postgresql, mysql or sqlite: write SQL in that dialect),
        the user's description of what the database contains, its write mode (never: db_exec is refused; ask: every
        db_exec waits for the user's approval; allow: db_exec runs directly) and the ceilings for results
        (max_rows, max_bytes, timeout_seconds), which tool arguments can lower but not raise.
        """)]
    public static Task<CallToolResult> ListProfiles(
        ToolExecutor executor,
        ClientSession session,
        IProfileStore profiles,
        McpServer server,
        CancellationToken cancellationToken) =>
        executor.RunAsync(
            new ToolCall(session, Name),
            server,
            async ct =>
            {
                var all = await profiles.ListAsync(ct).ConfigureAwait(false);
                var visible = all
                    .Where(p => p.EnabledForAgents)
                    .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(ProfileSummary.From)
                    .ToList();
                return new ProfileList(visible);
            },
            cancellationToken);

    internal sealed record ProfileList(IReadOnlyList<ProfileSummary> Profiles);

    /// <summary>
    /// What an agent may know about a profile (SPEC 5): never the connection string, host,
    /// user name or secret. Built field by field so a new <see cref="Profile"/> property can
    /// never leak by default.
    /// </summary>
    internal sealed record ProfileSummary(string Name, string Kind, string Description, string WriteMode, ProfileLimits Limits)
    {
        public static ProfileSummary From(Profile profile) => new(
            profile.Name,
            KindName(profile.Kind),
            profile.Description,
            WriteModeName(profile.WriteMode),
            new ProfileLimits(
                profile.QueryCeiling.MaxRows,
                profile.QueryCeiling.MaxBytes,
                (long)Math.Ceiling(profile.QueryCeiling.Timeout.TotalSeconds)));

        public static string KindName(DatabaseKind kind) => kind switch
        {
            DatabaseKind.PostgreSql => "postgresql",
            DatabaseKind.MySql => "mysql",
            DatabaseKind.Sqlite => "sqlite",
            _ => "unknown",
        };

        public static string WriteModeName(WriteMode mode) => mode switch
        {
            Core.Contracts.WriteMode.Ask => "ask",
            Core.Contracts.WriteMode.Allow => "allow",
            _ => "never",
        };
    }

    internal sealed record ProfileLimits(int MaxRows, long MaxBytes, long TimeoutSeconds);
}
