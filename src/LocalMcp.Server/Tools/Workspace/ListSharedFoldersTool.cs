using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

[McpServerToolType]
internal static class ListSharedFoldersTool
{
    public const string Name = "list_shared_folders";

    public const string PathFormat = "<folder name>/<relative path>";

    [McpServerTool(Name = Name, Title = "List shared folders", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the folders the user has shared for workspace_import and workspace_export, the only file access
        local-mcp gives. Call it before importing or exporting a file. Each folder has a name and its access:
        read_only (you can import files from it) or read_write (you can also export files to it). Name a file as
        <folder name>/<relative path>, for example 'reports/2026/sales.csv'; absolute paths, drive letters and
        paths that leave the folder are refused. Returns folders, path_format and a note.
        """)]
    public static Task<CallToolResult> ListSharedFolders(
        ToolExecutor executor,
        ClientSession session,
        ISharedFolders folders,
        McpServer server,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name);
        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var all = await folders.ListAsync(ct).ConfigureAwait(false);
                var visible = all
                    .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(FolderSummary.From)
                    .ToList();
                call.RowCount = visible.Count;
                return new FolderList(visible, PathFormat, Note(visible));
            },
            cancellationToken);
    }

    private static string Note(List<FolderSummary> folders)
    {
        if (folders.Count == 0)
        {
            return "The user has not shared any folders, so workspace_import and workspace_export cannot be used. "
                + "If you need them, ask the user to add a folder under Shared folders in the local-mcp app.";
        }

        var example = folders.FirstOrDefault(f => f.Access == FolderAccess.ReadWrite) ?? folders[0];
        return $"Name files as {PathFormat}, for example '{example.Name}/data.csv'. "
            + "read_only folders can only be imported from; workspace_export needs a read_write folder.";
    }

    internal sealed record FolderList(IReadOnlyList<FolderSummary> Folders, string PathFormat, string Note);

    /// <summary>
    /// What an agent may know about a shared folder: its name and access, never its absolute
    /// path or id. Built field by field so a new <see cref="SharedFolder"/> property can never
    /// leak by default.
    /// </summary>
    internal sealed record FolderSummary(string Name, FolderAccess Access)
    {
        public static FolderSummary From(SharedFolder folder) => new(folder.Name, folder.Access);
    }
}
