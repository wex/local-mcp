using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Reads a saved workspace or a DuckDB file and creates tables in the session's scratch
/// workspace: not read-only, not destructive (see <see cref="WorkspaceLoadTool"/>; the saved
/// workspace or file is only read), idempotent (a repeated call fails on the existing tables
/// or, with replace, creates the same tables again).
/// </remarks>
[McpServerToolType]
internal static class WorkspaceOpenTool
{
    public const string Name = "workspace_open";

    [McpServerTool(Name = Name, Title = "Open a saved workspace", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Copies the tables of a saved workspace (from workspace_save; list_saved_workspaces shows them) or of a DuckDB
        file in a shared folder into this session's workspace, so you can continue with workspace_query. Give 'name'
        for a saved workspace or 'path' for a file, as <folder name>/<relative path>.duckdb (folder names from
        list_shared_folders); pass exactly one. Only tables are copied, under their own names; views and macros in
        the file are ignored, and a file with generated columns or from a newer DuckDB version is refused with
        USAGE. When a table of the same name already exists in the workspace the call fails with USAGE and changes
        nothing, unless 'replace' is true, which replaces those tables. The workspace size limit applies
        (LIMIT_EXCEEDED). Returns name or path, tables (name, columns, row_count) and elapsed_ms.
        """)]
    public static Task<CallToolResult> Open(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        ISharedFolders folders,
        IProfileStore profiles,
        ApiAccess apis,
        ClientPolicies policies,
        McpServer server,
        [Description("Name of a saved workspace from list_saved_workspaces. Leave out when giving 'path'.")] string? name = null,
        [Description("A .duckdb file in a shared folder, as <folder name>/<relative path>.duckdb. Leave out when giving 'name'.")] string? path = null,
        [Description("Replace workspace tables that have the same names as tables being opened. Default false.")] bool replace = false,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            ArgumentsJson = ToolArguments.ArgumentsJson(("name", name), ("path", path), ("replace", replace)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                // Reading a shared folder is a per-client opt-in for remote clients. Refused
                // before the path is resolved, so the answer says nothing about what exists.
                if (ToolArguments.Optional(path) is not null)
                {
                    policies.For(session).CheckReadSharedFolders();
                }

                var source = await WorkspaceArguments.SavedLocationAsync(name, path, folders, FileIntent.Read, overwrite: false, ct).ConfigureAwait(false);

                // A remote client opens only a saved workspace whose sources are all on its
                // allowlist; any other is unknown to it, as a missing one (SPEC 7.4).
                var access = await SavedWorkspaceAccess.ForAsync(policies.For(session), profiles, apis.ListOrNoneAsync, ct).ConfigureAwait(false);
                var result = await workspaces.OpenAsync(session.SessionId, source, replace, access.Filter, ct).ConfigureAwait(false);
                call.RowCount = result.Tables.Sum(t => t.RowCount);
                return new OpenOutput(
                    source.Name,
                    source.File is { } file ? WorkspaceArguments.AgentPath(path!, file.Folder) : null,
                    result.Tables.Select(WorkspaceTablesTool.TableOutput.From).ToList(),
                    result.ElapsedMs);
            },
            cancellationToken);
    }

    internal sealed record OpenOutput(string? Name, string? Path, IReadOnlyList<WorkspaceTablesTool.TableOutput> Tables, long ElapsedMs);
}
