using System.ComponentModel;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Reads a file and creates a workspace table: not read-only, not destructive (see
/// <see cref="WorkspaceLoadTool"/>), idempotent (a repeated call fails on the existing table
/// or, with replace, creates the same table again).
/// </remarks>
[McpServerToolType]
internal static class WorkspaceImportTool
{
    public const string Name = "workspace_import";

    [McpServerTool(Name = Name, Title = "Import a file into the workspace", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Loads a file from a folder the user has shared into a new table in this session's workspace: CSV, Parquet,
        Excel (.xlsx), JSON or NDJSON. Call list_shared_folders first for the folder names; 'path' is
        <folder name>/<relative path>, for example 'reports/sales.csv'. The format comes from the file extension
        (.csv, .parquet, .xlsx, .json, .ndjson or .jsonl) unless 'format' is given. Excel: one sheet, the first
        unless 'sheet' names one; its first row with values is the header; column types are inferred (BIGINT,
        DOUBLE, BOOLEAN, TIMESTAMP for date-formatted cells, otherwise VARCHAR); formulas give the values Excel
        saved and are never calculated; .xlsm, .xlsb and .xls files are refused. JSON: an array of objects, or
        objects; NDJSON: one object per line; nested objects and arrays become STRUCT and LIST columns. A table
        that already exists fails with USAGE unless 'replace' is true. Returns table, columns (name, DuckDB type)
        and row_count; then query the table with workspace_query.
        """)]
    public static Task<CallToolResult> Import(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        ISharedFolders folders,
        McpServer server,
        [Description("The file to read, as <folder name>/<relative path> (folder names from list_shared_folders).")] string path,
        [Description("Name of the workspace table to create: a letter or _ followed by letters, digits or _ (at most 63 characters, case-insensitive).")] string table,
        [Description("'csv', 'parquet', 'xlsx', 'json' or 'ndjson'. Leave out to take it from the file extension.")] string? format = null,
        [Description("Excel only: the name of the sheet to read (case-insensitive). Leave out to read the first sheet.")] string? sheet = null,
        [Description("Replace the table if it already exists. Default false.")] bool replace = false,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            ArgumentsJson = ToolArguments.ArgumentsJson(("path", path), ("table", table), ("format", format), ("sheet", sheet), ("replace", replace)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var source = ToolArguments.Required(path, nameof(path));
                var name = WorkspaceArguments.Table(table);
                var fileFormat = WorkspaceArguments.ImportFormat(format, source);
                var options = new ImportOptions { Sheet = WorkspaceArguments.Sheet(sheet, fileFormat) };

                var file = await folders.ResolveAsync(source, FileIntent.Read, overwrite: false, ct).ConfigureAwait(false);
                var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);
                var imported = await workspace.ImportAsync(name, file, fileFormat, replace, options, ct).ConfigureAwait(false);
                call.RowCount = imported.RowCount;
                return new ImportOutput(imported.Name, imported.Columns, imported.RowCount);
            },
            cancellationToken);
    }

    /// <summary>Same field names as <c>workspace_load</c>'s result.</summary>
    internal sealed record ImportOutput(string Table, IReadOnlyList<ColumnInfo> Columns, long RowCount);
}
