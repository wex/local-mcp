using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

[McpServerToolType]
internal static class DbQueryTool
{
    public const string Name = "db_query";

    [McpServerTool(Name = Name, Title = "Run a read-only SQL query", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Runs one read-only SQL statement (SELECT, WITH, SHOW, EXPLAIN, ...) against a profile and returns the rows.
        Read-only is enforced by the database: any change fails with READ_ONLY_VIOLATION and is rolled back; use
        db_exec for writes. Pass values in 'params' and write ? where each goes (?? for a literal question mark);
        never paste values into the SQL. One statement per call. Results are capped by the profile's max_rows,
        max_bytes and timeout; when a cap is hit 'truncated' is true, so filter, aggregate or page in SQL rather
        than reading everything. Returns columns (name, database type), rows as objects keyed by column name,
        row_count, truncated and elapsed_ms. Large integers and DECIMAL values come back as strings, timestamps
        as RFC 3339 strings and binary data as base64.
        """)]
    public static Task<CallToolResult> Query(
        ToolExecutor executor,
        ClientSession session,
        IQueryRunner runner,
        ClientPolicies policies,
        ApiAccess apis,
        McpServer server,
        [Description("Profile name from list_profiles.")] string profile,
        [Description("One SQL statement in the profile's dialect, with ? placeholders for values.")] string sql,
        [Description("Values for the ? placeholders, in order. Each is a string, number, boolean or null.")] JsonElement[]? @params = null,
        [Description("Return at most this many rows. Can only lower the profile's limit.")] int? max_rows = null,
        [Description("Cap on the size of the serialised result in bytes. Can only lower the profile's limit.")] long? max_bytes = null,
        [Description("Query timeout in seconds. Can only lower the profile's limit.")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Profile = profile,
            Statement = sql,
            ParametersJson = ToolArguments.ParametersJson(@params),
            ArgumentsJson = ToolArguments.ArgumentsJson(("max_rows", max_rows), ("max_bytes", max_bytes), ("timeout_seconds", timeout_seconds)),
        };

        return executor.RunAsync(
            call,
            server,
            ct => apis.HintApiAsync(policies.For(session), profile, async () =>
            {
                var request = new StatementRequest(
                    ToolArguments.Required(profile, nameof(profile)),
                    ToolArguments.Required(sql, nameof(sql)),
                    ToolArguments.ConvertParameters(@params),
                    ToolArguments.Limits(max_rows, max_bytes, timeout_seconds));

                var result = await policies.Queries(session, runner).QueryAsync(request, ct).ConfigureAwait(false);
                call.RowCount = result.RowCount;
                return QueryOutput.From(result, TruncationNote(result, server));
            }, ct),
            cancellationToken);
    }

    private static string? TruncationNote(QueryResult result, McpServer server)
    {
        if (!result.Truncated)
        {
            return null;
        }

        var hasWorkspace = server.ServerOptions.ToolCollection?.TryGetPrimitive("workspace_load", out _) == true;
        return hasWorkspace
            ? "The result was cut off at the row or size limit. Narrow or aggregate the query, page with LIMIT/OFFSET, or use workspace_load to work with the full result."
            : "The result was cut off at the row or size limit. Narrow or aggregate the query, or page with LIMIT/OFFSET.";
    }

    /// <summary>The SPEC 6 result shape, plus a note when it was truncated.</summary>
    internal sealed record QueryOutput(
        IReadOnlyList<ColumnInfo> Columns,
        IReadOnlyList<JsonObject> Rows,
        int RowCount,
        bool Truncated,
        long ElapsedMs,
        string? Note)
    {
        public static QueryOutput From(QueryResult result, string? note) =>
            new(result.Columns, result.Rows, result.RowCount, result.Truncated, result.ElapsedMs, note);
    }
}
