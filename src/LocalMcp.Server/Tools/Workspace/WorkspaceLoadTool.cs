using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Annotations of the workspace tools: the workspace is the session's own scratch database,
/// invisible to the user and to other sessions and deleted when the session ends. Tools that
/// change it (<c>workspace_load</c>, <c>workspace_import</c>, <c>workspace_query</c>) are
/// therefore not read-only, but not destructive either: replacing or dropping a scratch table
/// destroys nothing of the user's. Only <c>workspace_export</c> and <c>workspace_save</c> write
/// what the user keeps (a file, a saved workspace), and with <c>overwrite</c> they replace one, so
/// they alone are destructive. <c>workspace_open</c> only reads a saved workspace or file.
/// </remarks>
[McpServerToolType]
internal static class WorkspaceLoadTool
{
    public const string Name = "workspace_load";

    [McpServerTool(Name = Name, Title = "Load a query result into the workspace", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Runs one read-only SQL statement against a profile and stores the whole result as a table in this
        session's workspace, a private DuckDB database, without sending the rows to you. Use it instead of
        db_query when the result is too large for the conversation (a db_query result with 'truncated': true),
        when you want to keep a result for several analyses, or to combine data from different profiles; then
        work on the table with workspace_query, or write it to a file with workspace_export. The statement runs
        read-only on the source exactly like db_query: the profile's SQL dialect, one statement, values in
        'params' with ? placeholders. Source types are kept exactly (DECIMAL stays DECIMAL, timestamps keep their
        zone). Loading has its own limits per profile (rows, bytes, time; usually far above db_query's);
        max_rows, max_bytes and timeout_seconds can only lower them. When a row or byte limit is reached the rows
        loaded so far are kept and 'truncated' is true; reaching the workspace size cap fails with
        LIMIT_EXCEEDED. A table that already exists fails with USAGE unless 'replace' is true. Returns table,
        columns (name, DuckDB type), row_count, truncated and elapsed_ms.
        """)]
    public static Task<CallToolResult> Load(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        IWorkspaceLoader loader,
        ClientPolicies policies,
        McpServer server,
        [Description("Profile name from list_profiles; the source database.")] string profile,
        [Description("One read-only SQL statement in the profile's dialect, with ? placeholders for values.")] string sql,
        [Description("Name of the workspace table to create: a letter or _ followed by letters, digits or _ (at most 63 characters, case-insensitive).")] string table,
        [Description("Values for the ? placeholders, in order. Each is a string, number, boolean or null.")] JsonElement[]? @params = null,
        [Description("Replace the table if it already exists. Default false.")] bool replace = false,
        [Description("Load at most this many rows. Can only lower the profile's load limit.")] long? max_rows = null,
        [Description("Stop loading after about this many bytes of data. Can only lower the profile's load limit.")] long? max_bytes = null,
        [Description("Timeout for the whole load in seconds. Can only lower the profile's load limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Profile = profile,
            Statement = sql,
            ParametersJson = ToolArguments.ParametersJson(@params),
            ArgumentsJson = ToolArguments.ArgumentsJson(("table", table), ("replace", replace), ("max_rows", max_rows), ("max_bytes", max_bytes), ("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var request = new LoadRequest(
                    ToolArguments.Required(profile, nameof(profile)),
                    ToolArguments.Required(sql, nameof(sql)),
                    ToolArguments.ConvertParameters(@params),
                    WorkspaceArguments.Table(table),
                    replace,
                    WorkspaceArguments.LoadLimits(max_rows, max_bytes, timeout_seconds));

                var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);

                // Where the loader resolves the profile: one outside a remote client's policy
                // fails as a missing one does there, and the client's caps lower the limits.
                var policy = policies.For(session);
                policy.CheckProfile(request.Profile);
                request = request with { Limits = policy.Cap(request.Limits) };

                var result = await loader.LoadAsync(workspace, request, ct).ConfigureAwait(false);
                call.RowCount = result.Table.RowCount;
                return LoadOutput.From(result);
            },
            cancellationToken);
    }

    internal sealed record LoadOutput(
        string Table,
        IReadOnlyList<ColumnInfo> Columns,
        long RowCount,
        bool Truncated,
        long ElapsedMs,
        string? Note)
    {
        public static LoadOutput From(LoadResult result) => new(
            result.Table.Name,
            result.Table.Columns,
            result.Table.RowCount,
            result.Truncated,
            result.ElapsedMs,
            result.Truncated
                ? "The load stopped at the max_rows or max_bytes limit; the table holds the rows loaded so far. Narrow the query, or load the rest in parts into other tables."
                : null);
    }
}
