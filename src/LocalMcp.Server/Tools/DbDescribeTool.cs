using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools;

[McpServerToolType]
internal static class DbDescribeTool
{
    public const string Name = "db_describe";

    [McpServerTool(Name = Name, Title = "Describe a table", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Describes one table or view: its columns (name, database type, nullable, default), primary key, foreign
        keys (with the referenced table and columns) and indexes. A table that does not exist fails with USAGE;
        use db_tables to see what exists.
        """)]
    public static Task<CallToolResult> Describe(
        ToolExecutor executor,
        ClientSession session,
        IQueryRunner runner,
        ClientPolicies policies,
        ApiAccess apis,
        McpServer server,
        [Description("Profile name from list_profiles.")] string profile,
        [Description("Table or view name, optionally schema-qualified as schema.name; quote parts the way the dialect does when needed.")] string table,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name) { Profile = profile, ArgumentsJson = ToolArguments.ArgumentsJson(("table", table)) };
        return executor.RunAsync(
            call,
            server,
            ct => apis.HintApiAsync(policies.For(session), profile, () => policies.Queries(session, runner).DescribeAsync(
                ToolArguments.Required(profile, nameof(profile)),
                ToolArguments.Required(table, nameof(table)),
                ct), ct),
            cancellationToken);
    }
}
