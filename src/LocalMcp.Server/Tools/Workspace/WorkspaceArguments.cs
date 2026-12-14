using LocalMcp.Core.Contracts;

namespace LocalMcp.Server.Tools.Workspace;

/// <summary>Validation and conversion of the workspace tools' own arguments.</summary>
internal static class WorkspaceArguments
{
    /// <summary>Throws <see cref="ErrorCode.Usage"/> unless <paramref name="table"/> is a valid workspace table name.</summary>
    public static string Table(string? table)
    {
        var name = ToolArguments.Required(table, "table");
        if (!WorkspaceNames.IsValidTable(name))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{Shorten(name)}' is not a valid workspace table name. Use a letter or _ followed by letters, digits or _, at most {WorkspaceNames.MaxLength} characters.");
        }

        return name;
    }

    /// <summary>
    /// Maps the optional <c>workspace_load</c> limit arguments to <see cref="RequestedLoadLimits"/>;
    /// null when none is given. Each given value must be positive.
    /// </summary>
    public static RequestedLoadLimits? LoadLimits(long? maxRows, long? maxBytes, int? timeoutSeconds)
    {
        if (maxRows is null && maxBytes is null && timeoutSeconds is null)
        {
            return null;
        }

        RequirePositive(maxRows, "max_rows");
        RequirePositive(maxBytes, "max_bytes");
        RequirePositive(timeoutSeconds, "timeout_seconds");
        return new RequestedLoadLimits(
            maxRows,
            maxBytes,
            timeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null);
    }

    /// <summary>
    /// The format of a file to import: the <c>format</c> argument when given (csv, parquet, xlsx,
    /// json or ndjson, any case), otherwise the extension of <paramref name="path"/> (.csv,
    /// .parquet or .pq, .xlsx, .json, .ndjson or .jsonl). Excel files that are macro-enabled,
    /// binary or in the old format (.xlsm, .xlsb, .xls, ...) are refused whatever the argument says.
    /// </summary>
    public static FileFormat ImportFormat(string? format, string path)
    {
        if (RefusedExcelExtension(path) is { } extension)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"{extension} files cannot be imported: macro-enabled (.xlsm), binary (.xlsb) and old (.xls) Excel files are refused. Save the sheet in Excel as .xlsx (Excel Workbook) or .csv and import that.");
        }

        return Format(format, path, "'csv', 'parquet', 'xlsx', 'json' or 'ndjson'", ".csv, .parquet, .xlsx, .json or .ndjson");
    }

    /// <summary>
    /// The format of a file to export, as <see cref="ImportFormat"/>: Excel is written only as
    /// .xlsx, so a name ending in .xlsm, .xlsb, .xls and the like is refused whatever the
    /// argument says.
    /// </summary>
    public static FileFormat ExportFormat(string? format, string path)
    {
        if (RefusedExcelExtension(path) is { } extension)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"{extension} files cannot be written: Excel export writes .xlsx (Excel Workbook) files only. Name the file .xlsx.");
        }

        return Format(format, path, "'csv', 'parquet', 'xlsx', 'json' or 'ndjson'", ".csv, .parquet, .xlsx, .json or .ndjson");
    }

    /// <summary>
    /// The <c>sheet</c> argument of <c>workspace_import</c> and <c>workspace_export</c>: only for
    /// Excel, at most 255 characters (Excel's own sheet names have at most 31; the workspace checks
    /// a sheet it writes against Excel's rules). Null when not given.
    /// </summary>
    public static string? Sheet(string? sheet, FileFormat format)
    {
        if (ToolArguments.Optional(sheet) is not { } given)
        {
            return null;
        }

        if (format != FileFormat.Xlsx)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The argument 'sheet' applies only to Excel (.xlsx) files.");
        }

        if (given.Length > 255)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The argument 'sheet' is longer than a sheet name can be.");
        }

        return given;
    }

    private static FileFormat Format(string? format, string path, string formats, string extensions)
    {
        if (ToolArguments.Optional(format) is { } given)
        {
            return given.Trim().ToUpperInvariant() switch
            {
                "CSV" => FileFormat.Csv,
                "PARQUET" => FileFormat.Parquet,
                "XLSX" => FileFormat.Xlsx,
                "JSON" => FileFormat.Json,
                "NDJSON" => FileFormat.Ndjson,
                _ => throw new LocalMcpException(ErrorCode.Usage, $"The argument 'format' must be {formats}, not '{Shorten(given)}'."),
            };
        }

        return Extension(path) switch
        {
            ".CSV" => FileFormat.Csv,
            ".PARQUET" or ".PQ" => FileFormat.Parquet,
            ".XLSX" => FileFormat.Xlsx,
            ".JSON" => FileFormat.Json,
            ".NDJSON" or ".JSONL" => FileFormat.Ndjson,
            _ => throw new LocalMcpException(
                ErrorCode.Usage,
                $"The format cannot be told from the file name. Name the file {extensions}, or pass format {formats}."),
        };
    }

    /// <summary>The extension of <paramref name="path"/> (lower case) when it is a macro-enabled, binary or old Excel file.</summary>
    private static string? RefusedExcelExtension(string path)
    {
        var extension = Extension(path);
        return extension is ".XLSM" or ".XLSB" or ".XLS" or ".XLTM" or ".XLAM" or ".XLA" or ".XLT"
            ? extension.ToLowerInvariant()
            : null;
    }

    private static string Extension(string path) => Path.GetExtension(path.Replace('\\', '/').TrimEnd()).ToUpperInvariant();

    /// <summary>
    /// The path as an agent writes it, <c>&lt;folder name&gt;/&lt;relative path&gt;</c>: built from
    /// the agent's own argument and the folder's name, never from the absolute path, with
    /// forward slashes and <c>.</c> and <c>..</c> segments removed. Call it only after
    /// <see cref="ISharedFolders.ResolveAsync"/> accepted <paramref name="path"/>.
    /// </summary>
    public static string AgentPath(string path, SharedFolder folder)
    {
        var segments = new List<string>();
        foreach (var segment in path.Split('/', '\\').Skip(1))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(segment);
        }

        segments.Insert(0, folder.Name);
        return string.Join('/', segments);
    }

    /// <summary>
    /// The <c>name</c> or <c>path</c> of <c>workspace_save</c> and <c>workspace_open</c>: exactly
    /// one must be given. A name must follow <see cref="SavedWorkspaceNames"/>; a path is
    /// <c>&lt;folder name&gt;/&lt;relative path&gt;.duckdb</c> and is resolved through
    /// <paramref name="folders"/> (for <see cref="FileIntent.Write"/> with the overwrite decision,
    /// or <see cref="FileIntent.Read"/>). Every failure is <see cref="ErrorCode.Usage"/>.
    /// </summary>
    public static async Task<SavedWorkspaceLocation> SavedLocationAsync(
        string? name,
        string? path,
        ISharedFolders folders,
        FileIntent intent,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        var givenName = ToolArguments.Optional(name);
        var givenPath = ToolArguments.Optional(path);
        if ((givenName is null) == (givenPath is null))
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                "Pass either 'name' (a saved workspace, see list_saved_workspaces) or 'path' (<folder name>/<file>.duckdb in a shared folder), not both.");
        }

        if (givenName is not null)
        {
            if (givenName.EndsWith(SavedWorkspaceNames.FileExtension, StringComparison.OrdinalIgnoreCase) || givenName.IndexOfAny(['/', '\\']) >= 0)
            {
                throw new LocalMcpException(
                    ErrorCode.Usage,
                    $"'{Shorten(givenName)}' looks like a file. A saved workspace name has no folder or extension; for a file in a shared folder pass 'path' instead.");
            }

            if (!SavedWorkspaceNames.IsValid(givenName))
            {
                throw new LocalMcpException(ErrorCode.Usage, $"'{Shorten(givenName)}' is not a valid saved workspace name. {SavedWorkspaceNames.Rule}");
            }

            return SavedWorkspaceLocation.Saved(givenName);
        }

        if (!Path.GetExtension(givenPath!.Replace('\\', '/').TrimEnd()).Equals(SavedWorkspaceNames.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"'path' must name a {SavedWorkspaceNames.FileExtension} file, as <folder name>/<relative path>{SavedWorkspaceNames.FileExtension}.");
        }

        var file = await folders.ResolveAsync(givenPath, intent, overwrite, cancellationToken).ConfigureAwait(false);
        return SavedWorkspaceLocation.InFile(file);
    }

    private static void RequirePositive(long? value, string name)
    {
        if (value is <= 0)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"The argument '{name}' must be a positive number.");
        }
    }

    private static string Shorten(string value) => value.Length <= 80 ? value : string.Concat(value.AsSpan(0, 80), "...");
}
