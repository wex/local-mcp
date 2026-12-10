using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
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
        tables with at most 50 table names, modified time in UTC, and a problem when the file cannot be read) and
        total_bytes.
        """)]
    public static Task<CallToolResult> List(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        McpServer server,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name);
        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var saved = await workspaces.Saved.ListAsync(ct).ConfigureAwait(false);
                call.RowCount = saved.Count;
                return new Listing(
                    saved.Select(s => new Entry(s.Name, s.SizeBytes, s.Tables.Count, s.Tables.Take(MaxTableNames).ToList(), s.Modified.UtcDateTime, s.Problem)).ToList(),
                    saved.Sum(s => s.SizeBytes));
            },
            cancellationToken);
    }

    internal sealed record Listing(IReadOnlyList<Entry> Workspaces, long TotalBytes);

    internal sealed record Entry(string Name, long Bytes, int TableCount, IReadOnlyList<string> Tables, DateTime Modified, string? Problem);
}
