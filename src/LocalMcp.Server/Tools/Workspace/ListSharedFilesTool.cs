using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

[McpServerToolType]
internal static class ListSharedFilesTool
{
    public const string Name = "list_shared_files";

    /// <summary>Default and ceiling for <c>max_entries</c>.</summary>
    public const int DefaultMaxEntries = 200;

    public const int MaxEntriesCeiling = 1000;

    [McpServerTool(Name = Name, Title = "List files in a shared folder", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Lists the files and subfolders of a shared folder, so you can find a file to import with workspace_import or
        check a name before workspace_export. 'path' is a shared folder name from list_shared_folders, optionally
        followed by a subfolder: 'reports' or 'reports/2026'. Not recursive: list a subfolder to look inside it.
        Returns the path, entries (name, type 'file' or 'folder', size in bytes for files, modified time in UTC) and
        truncated. Use '<path>/<name>' to refer to an entry in other tools.
        """)]
    public static Task<CallToolResult> ListSharedFiles(
        ToolExecutor executor,
        ClientSession session,
        ISharedFolders folders,
        McpServer server,
        [Description("A shared folder name, optionally followed by a subfolder: 'reports' or 'reports/2026'.")] string path,
        [Description("At most this many entries (default 200, at most 1000).")] int? max_entries = null,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name) { ArgumentsJson = ToolArguments.ArgumentsJson(("path", path), ("max_entries", max_entries)) };
        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var folder = ToolArguments.Required(path, nameof(path));
                if (max_entries is <= 0)
                {
                    throw new LocalMcpException(ErrorCode.Usage, "'max_entries' must be a positive number.");
                }

                var limit = Math.Min(max_entries ?? DefaultMaxEntries, MaxEntriesCeiling);
                var listing = await folders.ListFilesAsync(folder, limit, ct).ConfigureAwait(false);
                call.RowCount = listing.Entries.Count;
                return new Listing(
                    listing.Path,
                    listing.Entries.Select(e => new Entry(
                        e.Name,
                        e.Kind == SharedEntryKind.Folder ? "folder" : "file",
                        e.Size,
                        e.Modified.UtcDateTime)).ToList(),
                    listing.Truncated);
            },
            cancellationToken);
    }

    internal sealed record Listing(string Path, IReadOnlyList<Entry> Entries, bool Truncated);

    internal sealed record Entry(string Name, string Type, long? Size, DateTime Modified);
}
