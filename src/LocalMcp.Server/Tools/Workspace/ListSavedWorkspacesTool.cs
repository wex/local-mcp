using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

[McpServerToolType]
internal static class ListSavedWorkspacesTool
{
    public const string Name = "list_saved_workspaces";

    /// <summary>Table names listed per saved workspace; table_count has the full number.</summary>
    public const int MaxTableNames = 50;

    [McpServerTool(Name = Name, Title = "List saved workspaces", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the saved workspaces: sets of tables that workspace_save kept beyond a session, in this or an earlier
        session. Open one with workspace_open to work on its tables. Returns workspaces (name, bytes, table_count,
        tables with at most 50 table names, source_profiles: the profiles the tables were loaded from,
        source_apis: the APIs (list_apis) the tables were loaded from, unknown_origin: true when some rows came
        from a file or a table created with SQL, modified time in UTC, and a problem when the file cannot be read)
        and total_bytes.
        """)]
    public static Task<CallToolResult> List(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        IProfileStore profiles,
        ApiAccess apis,
        ClientPolicies policies,
        McpServer server,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name);
        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                // A remote client sees only the saved workspaces it may open (SPEC 7.4).
                var access = await SavedWorkspaceAccess.ForAsync(policies.For(session), profiles, apis.ListOrNoneAsync, ct).ConfigureAwait(false);
                var saved = (await workspaces.Saved.ListAsync(ct).ConfigureAwait(false)).Where(access.Allows).ToList();
                var known = await profiles.ListAsync(ct).ConfigureAwait(false);
                var knownApis = await apis.ListOrNoneAsync(ct).ConfigureAwait(false);
                call.RowCount = saved.Count;
                return new Listing(
                    saved.Select(s => new Entry(
                        s.Name,
                        s.SizeBytes,
                        s.Tables.Count,
                        s.Tables.Take(MaxTableNames).ToList(),
                        SavedWorkspaceAccess.ProfileNames(s, known),
                        SavedWorkspaceAccess.ApiNames(s, knownApis) is { Count: > 0 } names ? names : null,
                        s.Problem is null && s.HasUnknownOrigin ? true : null,
                        s.Modified.UtcDateTime,
                        s.Problem)).ToList(),
                    saved.Sum(s => s.SizeBytes));
            },
            cancellationToken);
    }

    internal sealed record Listing(IReadOnlyList<Entry> Workspaces, long TotalBytes);

    internal sealed record Entry(
        string Name,
        long Bytes,
        int TableCount,
        IReadOnlyList<string> Tables,
        IReadOnlyList<string> SourceProfiles,
        IReadOnlyList<string>? SourceApis,
        bool? UnknownOrigin,
        DateTime Modified,
        string? Problem);
}
