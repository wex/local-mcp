using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

[McpServerToolType]
internal static class WorkspaceTablesTool
{
    public const string Name = "workspace_tables";

    [McpServerTool(Name = Name, Title = "List workspace tables", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the tables in this session's workspace with their columns (name, DuckDB type) and row counts. The
        workspace is a private DuckDB database that belongs to this MCP session only and is deleted when the
        session ends; workspace_save keeps its tables. Its tables come from workspace_load (a query result from a
        profile), workspace_import (a file from a shared folder), workspace_open (a saved workspace) or CREATE TABLE
        in workspace_query. Returns tables.
        """)]
    public static Task<CallToolResult> Tables(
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
                var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);
                var tables = await workspace.ListTablesAsync(ct).ConfigureAwait(false);
                call.RowCount = tables.Count;
                return new TablesOutput(tables.Select(TableOutput.From).ToList());
            },
            cancellationToken);
    }

    internal sealed record TablesOutput(IReadOnlyList<TableOutput> Tables);

    /// <summary>A workspace table as the tools return it: name, columns (name, DuckDB type) and row count.</summary>
    internal sealed record TableOutput(string Name, IReadOnlyList<ColumnInfo> Columns, long RowCount)
    {
        public static TableOutput From(WorkspaceTableInfo table) => new(table.Name, table.Columns, table.RowCount);
    }
}
