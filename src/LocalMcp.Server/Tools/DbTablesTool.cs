using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

[McpServerToolType]
internal static class DbTablesTool
{
    public const string Name = "db_tables";

    [McpServerTool(Name = Name, Title = "List tables and views", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the tables and views of a profile's database, optionally only those in one schema. Each entry has
        schema (left out for SQLite's main database), name and kind (table or view). Use db_describe for the
        columns of one table, or db_schema for the columns of every table at once.
        """)]
    public static Task<CallToolResult> Tables(
        ToolExecutor executor,
        ClientSession session,
        IQueryRunner runner,
        ClientPolicies policies,
        ApiAccess apis,
        McpServer server,
        [Description("Profile name from list_profiles.")] string profile,
        [Description("Only list tables in this schema (PostgreSQL schema, MySQL database). Leave out for all schemas the account can see.")] string? schema = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name) { Profile = profile, ArgumentsJson = ToolArguments.ArgumentsJson(("schema", schema)) };
        return executor.RunAsync(
            call,
            server,
            ct => apis.HintApiAsync(policies.For(session), profile, async () =>
            {
                var tables = await policies.Queries(session, runner).ListTablesAsync(
                    ToolArguments.Required(profile, nameof(profile)),
                    ToolArguments.Optional(schema),
                    ct).ConfigureAwait(false);
                call.RowCount = tables.Count;
                return new TablesOutput(tables);
            }, ct),
            cancellationToken);
    }

    internal sealed record TablesOutput(IReadOnlyList<TableInfo> Tables);
}
