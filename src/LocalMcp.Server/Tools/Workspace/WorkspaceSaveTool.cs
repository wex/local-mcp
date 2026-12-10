using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Policy;
using LocalMcp.Server.Sessions;
using LocalMcp.Server.Tools.Apis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Writes a saved workspace (the user's data, kept across sessions) or a file in a shared
/// folder: not read-only, and destructive because with <c>overwrite</c> it replaces one.
/// Idempotent: a repeated call fails on the existing target or, with overwrite, writes the
/// same tables again.
/// </remarks>
[McpServerToolType]
internal static class WorkspaceSaveTool
{
    public const string Name = "workspace_save";

    [McpServerTool(Name = Name, Title = "Save the workspace", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Saves the tables of this session's workspace so they outlive the session: give 'name' to keep them as a
        saved workspace in the app (open it again in any later session with workspace_open; list_saved_workspaces
        shows the saved ones), or 'path' to write a DuckDB file to a folder the user has shared, as
        <folder name>/<relative path>.duckdb in a read_write folder from list_shared_folders. Pass exactly one of
        the two. Every table is saved with its columns and rows; views, macros, indexes and constraints are not,
        and a table with a generated column is refused. An existing saved workspace or file of that name fails with
        USAGE unless 'overwrite' is true, which replaces it. The saved workspace records which profiles its tables
        were loaded from (list_saved_workspaces shows them). Saved workspaces share a total size limit set by the
        user; reaching it fails with LIMIT_EXCEEDED. You cannot delete or rename saved workspaces; the user does
        that in the app. A name is 1-64 letters, digits, '.', '_' or '-', starting with a letter or digit, and is
        case-insensitive. Returns name or path, tables (table, row_count), bytes and elapsed_ms.
        """)]
    public static Task<CallToolResult> Save(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        ISharedFolders folders,
        IProfileStore profiles,
        ApiAccess apis,
        ClientPolicies policies,
        McpServer server,
        [Description("Name of the saved workspace to write, for example 'sales_2026'. Leave out when giving 'path'.")] string? name = null,
        [Description("A .duckdb file to write in a read_write shared folder, as <folder name>/<relative path>.duckdb. Leave out when giving 'name'.")] string? path = null,
        [Description("Replace the saved workspace or file if it already exists. Default false.")] bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            ArgumentsJson = ToolArguments.ArgumentsJson(("name", name), ("path", path), ("overwrite", overwrite)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                // Remote clients never write to shared folders. Refused before the path is
                // resolved, so the answer says nothing about which folders or files exist.
                if (ToolArguments.Optional(path) is not null)
                {
                    policies.For(session).CheckWriteSharedFolders();
                }

                var target = await WorkspaceArguments.SavedLocationAsync(name, path, folders, FileIntent.Write, overwrite, ct).ConfigureAwait(false);

                // A remote client replaces only a saved workspace it may open (SPEC 7.4).
                var access = await SavedWorkspaceAccess.ForAsync(policies.For(session), profiles, apis.ListOrNoneAsync, ct).ConfigureAwait(false);
                var result = await workspaces.SaveAsync(session.SessionId, target, overwrite, access.Filter, ct).ConfigureAwait(false);
                call.RowCount = result.Tables.Sum(t => t.RowCount);
                return new SaveOutput(
                    target.Name,
                    target.File is { } file ? WorkspaceArguments.AgentPath(path!, file.Folder) : null,
                    result.Tables.Select(t => new SavedTable(t.Name, t.RowCount)).ToList(),
                    result.Bytes,
                    result.ElapsedMs);
            },
            cancellationToken);
    }

    internal sealed record SaveOutput(string? Name, string? Path, IReadOnlyList<SavedTable> Tables, long Bytes, long ElapsedMs);

    internal sealed record SavedTable(string Table, long RowCount);
}
