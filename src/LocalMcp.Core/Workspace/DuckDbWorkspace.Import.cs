using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace.Excel;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// <c>workspace_import</c>: CSV, Parquet, JSON and NDJSON through DuckDB's built-in readers in
/// file mode; Excel through <see cref="XlsxWorkbook"/> and the table writer in agent mode (WP 8D).
/// </summary>
/// <remarks>
/// <para>JSON and NDJSON: <see cref="JsonFileCheck"/> reads the file once first (validity,
/// shape, depth and row size within <see cref="JsonFileLimits"/>), then
/// <c>system.main.read_json</c> reads it in file mode with only that file allowed, with
/// <c>maximum_depth</c> and <c>maximum_object_size</c> from the same limits and the whole file
/// sampled for the types, so a value that changes type late in the file widens the column
/// instead of failing. No extension is installed or loaded: <c>json</c> is built in.</para>
/// <para>Excel: the workbook is opened by the app, never by DuckDB (its <c>excel</c> extension
/// would have to be downloaded, which the lockdown forbids), so this path needs no file mode at
/// all: the rows go through the appender of an agent-mode connection. The gate, the timeout,
/// cancellation and the size guard are the same as for every import.</para>
/// <para>Every import is of unknown origin (SPEC 9.2).</para>
/// </remarks>
internal sealed partial class DuckDbWorkspace
{
    /// <summary>Room <c>read_json</c> gets above <see cref="JsonFileLimits.MaxObjectBytes"/>, which <see cref="JsonFileCheck"/> counts a little differently.</summary>
    private const int JsonObjectSlack = 1024 * 1024;

    public Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken) =>
        ImportAsync(table, file, format, replace, ImportOptions.Default, cancellationToken);

    public Task<WorkspaceTableInfo> ImportAsync(string table, ResolvedPath file, FileFormat format, bool replace, ImportOptions options, CancellationToken cancellationToken)
    {
        RequireTableName(table);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Sheet is not null && format != FileFormat.Xlsx)
        {
            throw new LocalMcpException(ErrorCode.Usage, "'sheet' applies only to Excel (.xlsx) files.");
        }

        return format switch
        {
            FileFormat.Csv or FileFormat.Parquet or FileFormat.Json or FileFormat.Ndjson => ImportWithDuckDbAsync(table, file, format, replace, cancellationToken),
            FileFormat.Xlsx => ImportExcelAsync(table, file, replace, options.Sheet, cancellationToken),
            _ => throw new LocalMcpException(ErrorCode.Usage, "The format must be csv, parquet, xlsx, json or ndjson."),
        };
    }

    private Task<WorkspaceTableInfo> ImportWithDuckDbAsync(string table, ResolvedPath file, FileFormat format, bool replace, CancellationToken cancellationToken)
    {
        var path = DuckDbSql.Literal(file.FullPath);
        var jsonLimits = _settings.FileLimits.Json;
        return RunAsync(
            _options.FileTimeout,
            "the import",
            ctx =>
            {
                var agent = AgentConnection();
                CheckReplace(agent, table, replace);
                var reader = format switch
                {
                    FileFormat.Csv => $"read_csv({path})",
                    FileFormat.Parquet => $"read_parquet({path})",
                    _ => ReadJson(path, CheckJson(file, format, jsonLimits, ctx.Token), jsonLimits),
                };

                var staging = DuckDbSql.NewStagingName("import");
                var guard = CreateSizeGuard(agent);
                var connection = FileConnection([file.FullPath]);
                try
                {
                    using var monitor = SizeMonitor.Start(this, guard, ctx.SizeExceeded);

                    // App-built SQL; the path is the one ISharedFolders resolved for this call, and
                    // the reader is named with its catalog so no agent macro can stand in for it.
                    ExecuteCancellable(connection, ctx, $"CREATE TABLE {DuckDbSql.MainTable(staging)} AS SELECT * FROM {DuckDbSql.System}{reader}");
                }
                catch
                {
                    DropQuietly(connection, staging);
                    CloseConnection();
                    throw;
                }

                // Back to agent mode before anything else touches the catalog.
                CloseConnection();
                agent = AgentConnection();
                try
                {
                    if (guard.Exceeded(SizeBytes))
                    {
                        throw LimitExceeded();
                    }

                    Publish(agent, staging, table, replace);
                    RecordOrigin("main", table, TableOrigin.Unknown);
                    return DescribeTable(agent, "main", table, ctx.Token);
                }
                catch
                {
                    DropQuietly(agent, staging);
                    throw;
                }
            },
            cancellationToken,
            Redactions(file.FullPath, AgentPath(file, Path.GetFullPath(file.FullPath)), file.Folder.Path, file.Folder.Name));
    }

    private Task<WorkspaceTableInfo> ImportExcelAsync(string table, ResolvedPath file, bool replace, string? sheetName, CancellationToken cancellationToken)
    {
        var limits = _settings.FileLimits.Xlsx;
        return RunAsync(
            _options.FileTimeout,
            "the import",
            ctx =>
            {
                var agent = AgentConnection();
                CheckReplace(agent, table, replace);
                using var stream = OpenImportFile(file);
                using var workbook = WithFileErrors(() => XlsxWorkbook.Open(stream, limits));
                var sheet = workbook.Sheet(sheetName);
                var shape = WithFileErrors(() => XlsxTable.Scan(workbook, sheet, ctx.Token));
                var columns = shape.Columns.Select(AppendColumn.From).ToList();

                // The gate is already held by this call, so the writer must not release it.
                var writer = WorkspaceTableWriter.Start(this, agent, table, columns, replace, TableOrigin.Unknown, ownsGate: false);
                try
                {
                    WithFileErrors(() =>
                    {
                        shape.Write(workbook, sheet, writer, ctx.Token);
                        return 0;
                    });
                    ctx.Token.ThrowIfCancellationRequested();
                    return writer.CompleteOnThisThread(ctx.Token);
                }
                finally
                {
                    // Drops the staging table unless the writer completed.
                    writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            },
            cancellationToken,
            Redactions(file.FullPath, AgentPath(file, Path.GetFullPath(file.FullPath)), file.Folder.Path, file.Folder.Name));
    }

    /// <summary>
    /// The file to read, opened by the app (Excel, and JSON's check). Other programs may keep it
    /// open, as Excel does with a workbook it shows. The message never names the path.
    /// </summary>
    private static FileStream OpenImportFile(ResolvedPath file)
    {
        try
        {
            return new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The file could not be opened for reading.", ex);
        }
    }

    /// <summary>Runs a read of the file, turning I/O failures into a <see cref="ErrorCode.Usage"/> error without the path.</summary>
    private static T WithFileErrors<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (IOException ex)
        {
            throw new LocalMcpException(ErrorCode.Usage, "The file could not be read to the end.", ex);
        }
    }

    private static string CheckJson(ResolvedPath file, FileFormat format, JsonFileLimits limits, CancellationToken cancellationToken)
    {
        using var stream = OpenImportFile(file);
        return WithFileErrors(() => JsonFileCheck.Check(stream, format, limits, cancellationToken));
    }

    private static string ReadJson(string pathLiteral, string jsonFormat, JsonFileLimits limits) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"read_json({pathLiteral}, format = {DuckDbSql.Literal(jsonFormat)}, maximum_depth = {limits.MaxDepth}, maximum_object_size = {(long)limits.MaxObjectBytes + JsonObjectSlack}, sample_size = -1)");
}
