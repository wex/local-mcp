using System.Globalization;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace LocalMcp.Core.Tests.Workspace;

/// <summary>
/// Builds small .xlsx files for tests with the Open XML SDK. Row values: a string is a shared
/// string, a number a number, a bool a boolean, a <see cref="DateTime"/> a date-formatted number
/// (style <see cref="DateStyle"/>, or <see cref="DateTimeStyle"/> with a time), null no cell, and
/// a <see cref="Cell"/> is written as given (its reference is filled in).
/// </summary>
internal sealed class XlsxBuilder
{
    /// <summary>Built-in format 14 (a date).</summary>
    public const uint DateStyle = 1;

    /// <summary>Custom format <c>yyyy-mm-dd hh:mm:ss</c>.</summary>
    public const uint DateTimeStyle = 2;

    /// <summary>Custom format <c>0.00 "days"</c>: a number, not a date.</summary>
    public const uint DaysStyle = 3;

    /// <summary>Built-in format 46, <c>[h]:mm:ss</c>.</summary>
    public const uint ElapsedStyle = 4;

    /// <summary>Custom format <c>[Red]#,##0</c>: a number, not a date.</summary>
    public const uint RedStyle = 5;

    private readonly List<string> _shared = [];
    private readonly List<(string Name, List<Row> Rows)> _sheets = [];

    public bool Date1904 { get; init; }

    public SpreadsheetDocumentType Type { get; init; } = SpreadsheetDocumentType.Workbook;

    public XlsxBuilder Sheet(string name, params object?[][] rows)
    {
        var list = new List<Row>();
        for (var r = 0; r < rows.Length; r++)
        {
            var row = new Row { RowIndex = (uint)(r + 1) };
            for (var c = 0; c < rows[r].Length; c++)
            {
                if (ToCell(rows[r][c]) is { } cell)
                {
                    cell.CellReference ??= Column(c + 1) + (r + 1).ToString(CultureInfo.InvariantCulture);
                    row.Append(cell);
                }
            }

            list.Add(row);
        }

        _sheets.Add((name, list));
        return this;
    }

    /// <summary>A sheet from rows built by the caller (references and row numbers as given).</summary>
    public XlsxBuilder SheetRows(string name, params Row[] rows)
    {
        _sheets.Add((name, [.. rows]));
        return this;
    }

    public static string Column(int column)
    {
        var name = string.Empty;
        while (column > 0)
        {
            var rem = (column - 1) % 26;
            name = (char)('A' + rem) + name;
            column = (column - 1) / 26;
        }

        return name;
    }

    public static Cell Inline(string text) => new() { DataType = CellValues.InlineString, InlineString = new InlineString(new Text(text) { Space = SpaceProcessingModeValues.Preserve }) };

    public static Cell Formula(string formula, string? cached, CellValues? type = null) => new()
    {
        CellFormula = new CellFormula(formula),
        CellValue = cached is null ? null : new CellValue(cached),
        DataType = type is null ? null : new EnumValue<CellValues>(type.Value),
    };

    public static Cell Error(string code) => new() { DataType = CellValues.Error, CellValue = new CellValue(code) };

    public static Cell Styled(double value, uint style) => new() { CellValue = new CellValue(value.ToString("R", CultureInfo.InvariantCulture)), StyleIndex = style };

    public static Cell Raw(string reference, string value) => new() { CellReference = reference, CellValue = new CellValue(value) };

    public void Save(string path)
    {
        using (var document = SpreadsheetDocument.Create(path, Type))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook(new WorkbookProperties { Date1904 = Date1904 ? true : null });
            var styles = workbookPart.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = Stylesheet();
            var sheets = new Sheets();
            uint id = 1;
            foreach (var (name, rows) in _sheets)
            {
                var part = workbookPart.AddNewPart<WorksheetPart>();
                part.Worksheet = new Worksheet(new SheetData(rows));
                sheets.Append(new Sheet { Name = name, SheetId = id++, Id = workbookPart.GetIdOfPart(part) });
            }

            workbookPart.Workbook.Append(sheets);
            if (_shared.Count > 0)
            {
                var sst = workbookPart.AddNewPart<SharedStringTablePart>();
                sst.SharedStringTable = new SharedStringTable(_shared.Select(s => new SharedStringItem(new Text(s) { Space = SpaceProcessingModeValues.Preserve })));
            }
        }
    }

    /// <summary>Saves, then replaces the XML of the entry <paramref name="entry"/> through <paramref name="change"/>.</summary>
    public static void ChangeEntry(string path, string entry, Func<string, string> change)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        var existing = zip.GetEntry(entry) ?? throw new InvalidOperationException($"No entry {entry}: {string.Join(", ", zip.Entries.Select(e => e.FullName))}");
        string xml;
        using (var reader = new StreamReader(existing.Open()))
        {
            xml = reader.ReadToEnd();
        }

        existing.Delete();
        var replaced = zip.CreateEntry(entry);
        using var writer = new StreamWriter(replaced.Open(), new UTF8Encoding(false));
        writer.Write(change(xml));
    }

    /// <summary>Adds an entry of <paramref name="bytes"/> bytes of <paramref name="fill"/>.</summary>
    public static void AddEntry(string path, string entry, int bytes, byte fill = 0)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        using var stream = zip.CreateEntry(entry, CompressionLevel.SmallestSize).Open();
        var buffer = new byte[64 * 1024];
        Array.Fill(buffer, fill);
        for (var left = bytes; left > 0; left -= buffer.Length)
        {
            stream.Write(buffer, 0, Math.Min(left, buffer.Length));
        }
    }

    private static Stylesheet Stylesheet() => new(
        new NumberingFormats(
            new NumberingFormat { NumberFormatId = 164, FormatCode = "yyyy-mm-dd hh:mm:ss" },
            new NumberingFormat { NumberFormatId = 165, FormatCode = "0.00 \"days\"" },
            new NumberingFormat { NumberFormatId = 166, FormatCode = "[Red]#,##0" }),
        new Fonts(new Font()),
        new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })),
        new Borders(new Border()),
        new CellStyleFormats(new CellFormat { NumberFormatId = 14 }),
        new CellFormats(
            new CellFormat { NumberFormatId = 0 },
            new CellFormat { NumberFormatId = 14, ApplyNumberFormat = true },
            new CellFormat { NumberFormatId = 164, ApplyNumberFormat = true },
            new CellFormat { NumberFormatId = 165, ApplyNumberFormat = true },
            new CellFormat { NumberFormatId = 46, ApplyNumberFormat = true },
            new CellFormat { NumberFormatId = 166, ApplyNumberFormat = true }));

    private Cell? ToCell(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case Cell cell:
                return cell;
            case string s:
                var index = _shared.IndexOf(s);
                if (index < 0)
                {
                    index = _shared.Count;
                    _shared.Add(s);
                }

                return new Cell { DataType = CellValues.SharedString, CellValue = new CellValue(index.ToString(CultureInfo.InvariantCulture)) };
            case bool b:
                return new Cell { DataType = CellValues.Boolean, CellValue = new CellValue(b ? "1" : "0") };
            case DateTime d:
                return Styled(d.ToOADate(), d.TimeOfDay == TimeSpan.Zero ? DateStyle : DateTimeStyle);
            case IConvertible number:
                return new Cell { CellValue = new CellValue(Convert.ToDouble(number, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)) };
            default:
                throw new ArgumentException($"No cell for {value.GetType().Name}.", nameof(value));
        }
    }
}
