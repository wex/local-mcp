using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

[McpServerToolType]
internal static class DbSchemaTool
{
    public const string Name = "db_schema";

    [McpServerTool(Name = Name, Title = "Describe a whole schema", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Describes every table and view of a profile's database (or of one schema) in one call: columns, primary
        keys, foreign keys and indexes, as db_describe does for one table. The result is capped by size; when the
        cap is reached whole tables are left out, 'truncated' is true and 'omitted_tables' names them, so call
        db_describe for those you need.
        """)]
    public static Task<CallToolResult> Schema(
        ToolExecutor executor,
        ClientSession session,
        IQueryRunner runner,
        ClientPolicies policies,
        ApiAccess apis,
        McpServer server,
        [Description("Profile name from list_profiles.")] string profile,
        [Description("Only describe tables in this schema (PostgreSQL schema, MySQL database). Leave out for all schemas the account can see.")] string? schema = null,
        [Description("Cap on the size of the result in bytes. Can only lower the profile's limit.")] long? max_bytes = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name) { Profile = profile, ArgumentsJson = ToolArguments.ArgumentsJson(("schema", schema), ("max_bytes", max_bytes)) };
        return executor.RunAsync(
            call,
            server,
            ct => apis.HintApiAsync(policies.For(session), profile, async () =>
            {
                var result = await policies.Queries(session, runner).SchemaAsync(
                    ToolArguments.Required(profile, nameof(profile)),
                    ToolArguments.Optional(schema),
                    ToolArguments.Limits(maxBytes: max_bytes),
                    ct).ConfigureAwait(false);
                call.RowCount = result.Tables.Count;
                return result;
            }, ct),
            cancellationToken);
    }
}
