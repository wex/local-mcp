using System.Globalization;
using DuckDB.NET.Data;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Workspace.Excel;

namespace LocalMcp.Core.Workspace;

/// <summary>What an Excel export did beyond writing the rows: the sheet's name and the cells it changed.</summary>
/// <param name="Sheet">The sheet written.</param>
/// <param name="CellsCut">Cells whose text was cut at Excel's 32,767 characters.</param>
/// <param name="CellsCleaned">Cells that had characters XML does not allow removed.</param>
internal sealed record XlsxExportSummary(string Sheet, long CellsCut, long CellsCleaned);

/// <summary>An export's result and, for Excel, its <see cref="XlsxExportSummary"/>.</summary>
internal sealed record ExportOutcome(ExportResult Result, XlsxExportSummary? Excel);

/// <summary>
/// <c>workspace_export</c> to Excel (WP 11E). The agent's query has already run into the
/// staging table in agent mode; here the app reads that table with its own SQL (a plain
/// <c>SELECT *</c> naming the catalog, no functions an agent macro could replace) and streams
/// the rows through <see cref="XlsxSheetWriter"/> into the temporary file. DuckDB never opens
/// the file, so the instance stays in agent mode with no allowed paths throughout.
/// </summary>
internal sealed partial class DuckDbWorkspace
{
    private XlsxExportSummary WriteExcel(DuckDBConnection agent, string staging, long rows, string temp, string sheetName, OperationContext ctx)
    {
        var limits = _settings.XlsxExport;

        // Excel's limits are checked before anything is written.
        var table = DescribeTable(agent, "main", staging, ctx.Token);
        if (table.Columns.Count > limits.MaxColumns)
        {
            throw new LocalMcpException(
                ErrorCode.LimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"The result has {table.Columns.Count:N0} columns; an Excel sheet holds at most {limits.MaxColumns:N0}. Select fewer columns, or export as csv or parquet."));
        }

        if (rows > limits.MaxDataRows)
        {
            throw new LocalMcpException(
                ErrorCode.LimitExceeded,
                string.Create(CultureInfo.InvariantCulture, $"The result has {rows:N0} rows; an Excel sheet holds at most {limits.MaxDataRows:N0} below its header. Filter or aggregate the rows, or export as csv or parquet."));
        }

        using var command = agent.CreateCommand();
#pragma warning disable CA2100 // App-built SQL: the staging table's name is quoted.
        command.CommandText = $"SELECT * FROM {DuckDbSql.MainTable(staging)}";
#pragma warning restore CA2100
        command.UseStreamingMode = true;
        using var registration = ctx.Token.Register(command.Cancel);
        using var reader = command.ExecuteReader();

        var count = reader.FieldCount;
        var types = new DuckDB.NET.Native.DuckDBType[count];
        var kinds = new XlsxCellKind[count];
        var columns = new XlsxColumn[count];
        for (var i = 0; i < count; i++)
        {
            types[i] = DuckDbValues.ParseType(reader.GetDataTypeName(i));
            kinds[i] = XlsxExportValues.KindOf(types[i]);
            columns[i] = new XlsxColumn(reader.GetName(i), XlsxExportValues.FormatOf(kinds[i]));
        }

        try
        {
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            return WriteRows(reader, stream, sheetName, columns, types, kinds, rows, limits, ctx.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The message would name the temporary file.
            throw new LocalMcpException(ErrorCode.Usage, "The Excel file could not be written to the shared folder (it may be full or not writable).", ex);
        }
    }

    private static XlsxExportSummary WriteRows(
        DuckDBDataReader reader,
        FileStream stream,
        string sheetName,
        XlsxColumn[] columns,
        DuckDB.NET.Native.DuckDBType[] types,
        XlsxCellKind[] kinds,
        long rows,
        XlsxExportLimits limits,
        CancellationToken token)
    {
        using var sheet = XlsxSheetWriter.Create(stream, sheetName, columns, rows, limits);
        long written = 0;
        while (reader.Read())
        {
            if (++written > rows)
            {
                // The staging table is the app's own and nothing else runs on this instance.
                throw new InvalidOperationException("The staging table grew while it was exported.");
            }

            // Cheap next to a row, and a row may have thousands of cells.
            token.ThrowIfCancellationRequested();
            sheet.StartRow();
            for (var i = 0; i < columns.Length; i++)
            {
                XlsxExportValues.Write(reader, i, types[i], kinds[i], sheet);
            }

            sheet.EndRow();
        }

        token.ThrowIfCancellationRequested();
        sheet.Complete();
        return new XlsxExportSummary(sheetName, sheet.CellsCut, sheet.CellsCleaned);
    }
}
