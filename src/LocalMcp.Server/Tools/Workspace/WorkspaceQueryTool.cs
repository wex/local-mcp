using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Not read-only: a statement may create, change or drop workspace tables. Not destructive
/// and not idempotent: see <see cref="WorkspaceLoadTool"/> for why scratch-table changes are
/// not destructive; an INSERT repeated adds rows again.
/// </remarks>
[McpServerToolType]
internal static class WorkspaceQueryTool
{
    public const string Name = "workspace_query";

    [McpServerTool(Name = Name, Title = "Run SQL in the workspace", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Runs one DuckDB SQL statement in this session's workspace and returns the rows in the same shape and with
        the same limits as db_query (columns, rows, row_count, truncated, elapsed_ms). Use it to analyse tables
        from workspace_load or workspace_import: aggregation, window functions, statistics, joins between tables
        loaded from different profiles. The statement may also create, change or drop workspace tables (CREATE
        TABLE ... AS, INSERT, DROP TABLE); this never touches the source databases. It cannot read or write
        files, install extensions or reach the network: use workspace_import and workspace_export for files.
        Pass values in 'params' and write ? where each goes (?? for a literal question mark). One statement per
        call. When 'truncated' is true, aggregate or filter further, page with LIMIT/OFFSET, or write the whole
        result to a file with workspace_export. workspace_tables lists the tables.
        """)]
    public static Task<CallToolResult> Query(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        ClientPolicies policies,
        McpServer server,
        [Description("One DuckDB SQL statement, with ? placeholders for values.")] string sql,
        [Description("Values for the ? placeholders, in order. Each is a string, number, boolean or null.")] JsonElement[]? @params = null,
        [Description("Return at most this many rows. Can only lower the workspace's limit.")] int? max_rows = null,
        [Description("Cap on the size of the serialised result in bytes. Can only lower the workspace's limit.")] long? max_bytes = null,
        [Description("Query timeout in seconds. Can only lower the workspace's limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Statement = sql,
            ParametersJson = ToolArguments.ParametersJson(@params),
            ArgumentsJson = ToolArguments.ArgumentsJson(("max_rows", max_rows), ("max_bytes", max_bytes), ("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var statement = ToolArguments.Required(sql, nameof(sql));
                var parameters = ToolArguments.ConvertParameters(@params);
                var limits = policies.For(session).Cap(ToolArguments.Limits(max_rows, max_bytes, timeout_seconds));

                var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);
                var result = await workspace.QueryAsync(statement, parameters, limits, ct).ConfigureAwait(false);
                call.RowCount = result.RowCount;
                return DbQueryTool.QueryOutput.From(
                    result,
                    result.Truncated
                        ? "The result was cut off at the row or size limit. Aggregate or filter further, page with LIMIT/OFFSET, or write the whole result to a file with workspace_export."
                        : null);
            },
            cancellationToken);
    }
}
