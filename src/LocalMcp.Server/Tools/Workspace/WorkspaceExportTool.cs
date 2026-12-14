using System.ComponentModel;
using System.Text.Json;
using LocalMcp.Core.Contracts;
using LocalMcp.Server.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LocalMcp.Server.Tools.Workspace;

/// <remarks>
/// Writes a file in a folder the user shared: not read-only, and destructive because with
/// <c>overwrite</c> it replaces the user's file. Idempotent: a repeated call fails on the
/// existing file or, with overwrite, writes the same file again.
/// </remarks>
[McpServerToolType]
internal static class WorkspaceExportTool
{
    public const string Name = "workspace_export";

    [McpServerTool(Name = Name, Title = "Export a workspace query to a file", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Runs one DuckDB SQL statement in this session's workspace and writes its whole result to a CSV, Parquet,
        Excel (.xlsx), JSON or NDJSON file in a folder the user has shared. There is no row limit and the rows do
        not pass through you, so this is how a large result reaches the user. Call list_shared_folders first: the
        folder must be read_write, 'path' is <folder name>/<relative path> (for example 'exports/sales_2026.xlsx')
        and its parent directory must exist. A file that already exists fails with USAGE unless 'overwrite' is
        true, which replaces it. The format comes from the file extension (.csv, .parquet, .xlsx, .json, .ndjson
        or .jsonl) unless 'format' is given. JSON is one array of row objects, NDJSON one row object per line.
        Excel: one sheet, named by 'sheet' (default Sheet1), with a bold, frozen header row; integers within
        +/-2^53, floating-point numbers and decimals with at most 15 significant digits are numbers (other values
        become text, so nothing is rounded), BOOLEAN is a boolean, DATE and TIMESTAMP are dates (TIMESTAMPTZ in
        UTC), everything else is text (nested values as JSON), and text is never a formula. An Excel sheet holds at
        most 1,048,575 rows and 16,384 columns: a larger result fails with LIMIT_EXCEEDED and nothing is written;
        text longer than 32,767 characters is cut. .xlsm, .xlsb and .xls files are refused. To export data from a
        profile, workspace_load it first. Pass values in 'params' with ? placeholders. Returns path, format,
        row_count, bytes and elapsed_ms; for Excel also sheet, cells_cut (text cut at 32,767 characters) and
        cells_cleaned (characters an Excel file cannot hold, such as control characters, removed).
        """)]
    public static Task<CallToolResult> Export(
        ToolExecutor executor,
        ClientSession session,
        IWorkspaceManager workspaces,
        ISharedFolders folders,
        McpServer server,
        [Description("One DuckDB SQL query over the workspace tables, with ? placeholders for values.")] string sql,
        [Description("The file to write, as <folder name>/<relative path> in a read_write folder from list_shared_folders.")] string path,
        [Description("Values for the ? placeholders, in order. Each is a string, number, boolean or null.")] JsonElement[]? @params = null,
        [Description("'csv', 'parquet', 'xlsx', 'json' or 'ndjson'. Leave out to take it from the file extension.")] string? format = null,
        [Description("Excel only: the sheet's name (1-31 characters, none of [ ] : * ? / \\, not 'History'). Default Sheet1.")] string? sheet = null,
        [Description("Replace the file if it already exists. Default false.")] bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var call = new ToolCall(session, Name)
        {
            Statement = sql,
            ParametersJson = ToolArguments.ParametersJson(@params),
            ArgumentsJson = ToolArguments.ArgumentsJson(("path", path), ("format", format), ("sheet", sheet), ("overwrite", overwrite)),
        };

        return executor.RunAsync(
            call,
            server,
            async ct =>
            {
                var statement = ToolArguments.Required(sql, nameof(sql));
                var target = ToolArguments.Required(path, nameof(path));
                var parameters = ToolArguments.ConvertParameters(@params);
                var fileFormat = WorkspaceArguments.ExportFormat(format, target);
                var options = new ExportOptions { Sheet = WorkspaceArguments.Sheet(sheet, fileFormat) };

                var file = await folders.ResolveAsync(target, FileIntent.Write, overwrite, ct).ConfigureAwait(false);
                var workspace = await workspaces.GetAsync(session.SessionId, ct).ConfigureAwait(false);
                var result = await workspace.ExportAsync(statement, parameters, file, fileFormat, options, ct).ConfigureAwait(false);
                call.RowCount = result.RowCount;

                // ExportResult.Path is the absolute path; the agent gets the path in its own terms.
                return new ExportOutput(WorkspaceArguments.AgentPath(target, file.Folder), result.Format, result.RowCount, result.Bytes, result.ElapsedMs)
                {
                    Sheet = result.Sheet,
                    CellsCut = result.CellsCut,
                    CellsCleaned = result.CellsCleaned,
                };
            },
            cancellationToken);
    }

    /// <summary>The Excel fields are null, and left out, for other formats.</summary>
    internal sealed record ExportOutput(string Path, FileFormat Format, long RowCount, long Bytes, long ElapsedMs)
    {
        public string? Sheet { get; init; }

        public long? CellsCut { get; init; }

        public long? CellsCleaned { get; init; }
    }
}
