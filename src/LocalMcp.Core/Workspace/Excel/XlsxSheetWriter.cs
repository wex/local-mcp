using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Spreadsheet;

namespace LocalMcp.Core.Workspace.Excel;

/// <summary>Caps on an Excel export: Excel's own sheet limits (PLAN 7i). Tests lower them.</summary>
internal sealed record XlsxExportLimits
{
    public static XlsxExportLimits Default { get; } = new();

    /// <summary>Data rows: Excel's 1,048,576 rows less the header.</summary>
    public long MaxDataRows { get; init; } = 1_048_575;

    /// <summary>Columns: Excel's 16,384 (A to XFD).</summary>
    public int MaxColumns { get; init; } = 16_384;

    /// <summary>Characters in one cell: Excel's 32,767. Longer text is cut.</summary>
    public int MaxCellChars { get; init; } = 32_767;
}

/// <summary>How a column's cells are formatted: dates and date-times get a number format.</summary>
internal enum XlsxColumnFormat
{
    General,
    Date,
    DateTime,
}

/// <summary>A column of an exported sheet: its header text and the format of its date cells.</summary>
internal sealed record XlsxColumn(string Header, XlsxColumnFormat Format);

/// <summary>
/// Writes one worksheet as an <c>.xlsx</c> package to a stream, row by row (WP 11E). Nothing is
/// held per row: the zip is written in <see cref="ZipArchiveMode.Create"/> mode, which streams
/// each entry to the output, and the sheet goes through the Open XML SDK's
/// <see cref="OpenXmlWriter"/>. The SDK's own package classes are not used for writing because
/// they keep every part in memory until the package is closed.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Text is always an inline string (<c>t="inlineStr"</c>), never a formula or a shared
/// string, so <c>=1+1</c> stays the text it was.</item>
/// <item>Characters XML 1.0 does not allow (control characters other than tab, line feed and
/// carriage return, U+FFFE, U+FFFF, unpaired surrogates) are removed; text longer than
/// <see cref="XlsxExportLimits.MaxCellChars"/> is cut (never inside a surrogate pair).
/// <see cref="CellsCleaned"/> and <see cref="CellsCut"/> count the cells, header included.</item>
/// <item>Excel reads <c>_xHHHH_</c> in text as an escaped character, so a literal one is
/// written as <c>_x005F_xHHHH_</c> and shows as it was.</item>
/// <item>The header row is bold and frozen; column widths come from the header text (and
/// fit a date), without scanning the data.</item>
/// </list>
/// </remarks>
internal sealed class XlsxSheetWriter : IDisposable
{
    /// <summary>The sheet name used when none is given.</summary>
    public const string DefaultSheetName = "Sheet1";

    private const string SheetPath = "xl/worksheets/sheet1.xml";
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string DocumentRelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";

    // Cell formats (cellXfs) of the styles part, by index.
    private const uint HeaderStyle = 1;
    private const uint DateStyle = 2;
    private const uint DateTimeStyle = 3;
    private const uint DateFormatId = 164;
    private const uint DateTimeFormatId = 165;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ZipArchive _archive;
    private readonly Stream _sheetStream;
    private readonly OpenXmlWriter _writer;
    private readonly XlsxExportLimits _limits;
    private readonly string[] _letters;
    private readonly uint[] _dateStyles;
    private readonly List<OpenXmlAttribute> _attributes = new(2);
    private readonly Row _row = new();
    private readonly Cell _cell = new();
    private readonly CellValue _value = new();
    private readonly InlineString _inline = new();
    private readonly Text _text = new();
    private readonly StringBuilder _builder = new();
    private long _rowNumber;
    private string _rowText = string.Empty;
    private bool _inRow;
    private bool _completed;

    private XlsxSheetWriter(ZipArchive archive, Stream sheetStream, OpenXmlWriter writer, XlsxExportLimits limits, IReadOnlyList<XlsxColumn> columns)
    {
        _archive = archive;
        _sheetStream = sheetStream;
        _writer = writer;
        _limits = limits;
        _letters = [.. Enumerable.Range(1, columns.Count).Select(ColumnLetters)];
        _dateStyles = [.. columns.Select(c => c.Format switch
        {
            XlsxColumnFormat.Date => DateStyle,
            XlsxColumnFormat.DateTime => DateTimeStyle,
            _ => 0u,
        })];
    }

    /// <summary>Cells whose text was cut at <see cref="XlsxExportLimits.MaxCellChars"/>.</summary>
    public long CellsCut { get; private set; }

    /// <summary>Cells that had characters XML does not allow removed.</summary>
    public long CellsCleaned { get; private set; }

    /// <summary>
    /// Starts a workbook with one sheet named <paramref name="sheetName"/> (already checked with
    /// <see cref="ExcelSheetNames"/>) and writes the header row. <paramref name="dataRows"/> is
    /// the number of rows that will follow, for the sheet's dimension. The stream stays open.
    /// </summary>
    public static XlsxSheetWriter Create(Stream output, string sheetName, IReadOnlyList<XlsxColumn> columns, long dataRows, XlsxExportLimits limits)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(sheetName);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(limits);
        if (columns.Count == 0 || columns.Count > limits.MaxColumns || dataRows < 0 || dataRows > limits.MaxDataRows)
        {
            throw new ArgumentOutOfRangeException(nameof(columns), "The sheet's size is outside Excel's limits; the caller checks them first.");
        }

        var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Utf8);
        Stream? sheetStream = null;
        OpenXmlWriter? writer = null;
        try
        {
            WriteFixedParts(archive, sheetName);
            sheetStream = archive.CreateEntry(SheetPath, CompressionLevel.Fastest).Open();
            writer = OpenXmlWriter.Create(sheetStream, Utf8);
            var sheet = new XlsxSheetWriter(archive, sheetStream, writer, limits, columns);
            sheet.WriteStart(columns, dataRows);
            return sheet;
        }
        catch
        {
            writer?.Dispose();
            sheetStream?.Dispose();
            archive.Dispose();
            throw;
        }
    }

    /// <summary>Starts the next data row; cells follow in increasing columns, then <see cref="EndRow"/>.</summary>
    public void StartRow()
    {
        if (_inRow || _completed)
        {
            throw new InvalidOperationException("A row is already open or the sheet is complete.");
        }

        _rowNumber++;
        StartRowElement();
    }

    public void EndRow()
    {
        if (!_inRow)
        {
            throw new InvalidOperationException("No row is open.");
        }

        _writer.WriteEndElement();
        _inRow = false;
    }

    /// <summary>A number cell; <paramref name="number"/> is in invariant xsd:double form (<c>-1.5</c>, <c>1E+20</c>).</summary>
    public void WriteNumber(int column, string number) => ValueCell(column, null, 0, number);

    public void WriteBoolean(int column, bool value) => ValueCell(column, "b", 0, value ? "1" : "0");

    /// <summary>A date or date-time as an Excel serial number, formatted by the column's format.</summary>
    public void WriteDate(int column, double serial) =>
        ValueCell(column, null, _dateStyles[column], serial.ToString("R", CultureInfo.InvariantCulture));

    /// <summary>A text cell (inline string), cleaned and cut as needed. Empty text writes no cell.</summary>
    public void WriteText(int column, string text) => TextCell(column, text, 0);

    /// <summary>Ends the sheet and the package. Without it, disposing leaves an incomplete file.</summary>
    public void Complete()
    {
        if (_inRow)
        {
            throw new InvalidOperationException("A row is still open.");
        }

        _writer.WriteEndElement(); // sheetData
        _writer.WriteEndElement(); // worksheet
        _writer.Close();
        _sheetStream.Dispose();
        _completed = true;
        _archive.Dispose();
    }

    public void Dispose()
    {
        _writer.Dispose();
        _sheetStream.Dispose();
        _archive.Dispose();
    }

    /// <summary>Excel's column name: 1 is A, 27 is AA, 16384 is XFD.</summary>
    internal static string ColumnLetters(int column)
    {
        Span<char> buffer = stackalloc char[8];
        var position = buffer.Length;
        while (column > 0)
        {
            column--;
            buffer[--position] = (char)('A' + (column % 26));
            column /= 26;
        }

        return new string(buffer[position..]);
    }

    /// <summary>True for a character XML 1.0 allows on its own (surrogates are checked in pairs).</summary>
    internal static bool IsXmlChar(char c) =>
        c is '\t' or '\n' or '\r' or (>= ' ' and <= '\uD7FF') or (>= '\uE000' and <= '\uFFFD');

    /// <summary>
    /// <paramref name="text"/> as it goes into a cell: characters XML does not allow removed,
    /// cut at <paramref name="maxChars"/>, and literal <c>_xHHHH_</c> escaped.
    /// </summary>
    internal static string Prepare(string text, int maxChars, StringBuilder builder, out bool cleaned, out bool cut)
    {
        cleaned = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (IsXmlChar(c))
            {
                continue;
            }

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
                continue;
            }

            cleaned = true;
            break;
        }

        if (cleaned)
        {
            builder.Clear();
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (IsXmlChar(c))
                {
                    builder.Append(c);
                }
                else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    builder.Append(c).Append(text[i + 1]);
                    i++;
                }
            }

            text = builder.ToString();
        }

        cut = text.Length > maxChars;
        var length = Math.Min(text.Length, maxChars);
        while (true)
        {
            if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }

            var escaped = EscapeUnderscores(length == text.Length ? text : text[..length], builder);
            if (escaped.Length <= maxChars)
            {
                return escaped;
            }

            // Escapes made it longer than a cell holds as written (Excel counts the shown
            // characters, but readers such as workspace_import count the written ones).
            cut = true;
            length -= escaped.Length - maxChars;
        }
    }

    /// <summary>Writes <c>_x005F_</c> for the underscore of each <c>_xHHHH_</c>, as Excel does.</summary>
    private static string EscapeUnderscores(string text, StringBuilder builder)
    {
        var at = FindEscape(text, 0);
        if (at < 0)
        {
            return text;
        }

        builder.Clear();
        var from = 0;
        while (at >= 0)
        {
            builder.Append(text, from, at - from).Append("_x005F_");
            from = at + 1;
            at = FindEscape(text, from);
        }

        return builder.Append(text, from, text.Length - from).ToString();
    }

    /// <summary>The index of the next <c>_xHHHH_</c> at or after <paramref name="start"/>, or -1.</summary>
    internal static int FindEscape(string text, int start)
    {
        for (var i = text.IndexOf("_x", start, StringComparison.Ordinal); i >= 0 && i + 7 <= text.Length; i = text.IndexOf("_x", i + 1, StringComparison.Ordinal))
        {
            if (text[i + 6] == '_' && char.IsAsciiHexDigit(text[i + 2]) && char.IsAsciiHexDigit(text[i + 3]) && char.IsAsciiHexDigit(text[i + 4]) && char.IsAsciiHexDigit(text[i + 5]))
            {
                return i;
            }
        }

        return -1;
    }

    private static void WriteFixedParts(ZipArchive archive, string sheetName)
    {
        WriteXml(archive, "[Content_Types].xml", w =>
        {
            const string ns = "http://schemas.openxmlformats.org/package/2006/content-types";
            w.WriteStartElement("Types", ns);
            Default(w, ns, "rels", "application/vnd.openxmlformats-package.relationships+xml");
            Default(w, ns, "xml", "application/xml");
            Override(w, ns, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
            Override(w, ns, "/" + SheetPath, "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
            Override(w, ns, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
            w.WriteEndElement();
        });

        WriteXml(archive, "_rels/.rels", w =>
        {
            w.WriteStartElement("Relationships", RelationshipNamespace);
            Relationship(w, "rId1", "officeDocument", "xl/workbook.xml");
            w.WriteEndElement();
        });

        WriteXml(archive, "xl/_rels/workbook.xml.rels", w =>
        {
            w.WriteStartElement("Relationships", RelationshipNamespace);
            Relationship(w, "rId1", "worksheet", "worksheets/sheet1.xml");
            Relationship(w, "rId2", "styles", "styles.xml");
            w.WriteEndElement();
        });

        // The workbook and the styles are small and fixed: written from the SDK's element classes.
        var workbook = new Workbook(
            new BookViews(new WorkbookView()),
            new Sheets(new Sheet { Name = sheetName, SheetId = 1, Id = "rId1" }));
        WriteElement(archive, "xl/workbook.xml", workbook);
        WriteElement(archive, "xl/styles.xml", Styles());
    }

    private static Stylesheet Styles()
    {
        static Font MakeFont(bool bold)
        {
            var font = new Font();
            if (bold)
            {
                font.Append(new Bold());
            }

            font.Append(new FontSize { Val = 11 }, new FontName { Val = "Calibri" }, new FontFamilyNumbering { Val = 2 });
            return font;
        }

        return new Stylesheet(
            new NumberingFormats(
                new NumberingFormat { NumberFormatId = DateFormatId, FormatCode = "yyyy-mm-dd" },
                new NumberingFormat { NumberFormatId = DateTimeFormatId, FormatCode = "yyyy-mm-dd hh:mm:ss" })
            { Count = 2 },
            new Fonts(MakeFont(bold: false), MakeFont(bold: true)) { Count = 2 },
            new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })) { Count = 2 },
            new Borders(new Border(new LeftBorder(), new RightBorder(), new TopBorder(), new BottomBorder(), new DiagonalBorder())) { Count = 1 },
            new CellStyleFormats(new CellFormat { NumberFormatId = 0, FontId = 0, FillId = 0, BorderId = 0 }) { Count = 1 },
            new CellFormats(
                new CellFormat { NumberFormatId = 0, FontId = 0, FillId = 0, BorderId = 0, FormatId = 0 },
                new CellFormat { NumberFormatId = 0, FontId = 1, FillId = 0, BorderId = 0, FormatId = 0, ApplyFont = true },
                new CellFormat { NumberFormatId = DateFormatId, FontId = 0, FillId = 0, BorderId = 0, FormatId = 0, ApplyNumberFormat = true },
                new CellFormat { NumberFormatId = DateTimeFormatId, FontId = 0, FillId = 0, BorderId = 0, FormatId = 0, ApplyNumberFormat = true })
            { Count = 4 },
            new CellStyles(new CellStyle { Name = "Normal", FormatId = 0, BuiltinId = 0 }) { Count = 1 });
    }

    private static void WriteXml(ZipArchive archive, string path, Action<XmlWriter> body)
    {
        using var stream = archive.CreateEntry(path, CompressionLevel.Fastest).Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = Utf8 });
        writer.WriteStartDocument(standalone: true);
        body(writer);
        writer.WriteEndDocument();
    }

    private static void WriteElement(ZipArchive archive, string path, OpenXmlElement element)
    {
        using var stream = archive.CreateEntry(path, CompressionLevel.Fastest).Open();
        using var writer = OpenXmlWriter.Create(stream, Utf8);
        writer.WriteStartDocument(true);
        writer.WriteElement(element);
        writer.Close();
    }

    private static void Default(XmlWriter w, string ns, string extension, string contentType)
    {
        w.WriteStartElement("Default", ns);
        w.WriteAttributeString("Extension", extension);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void Override(XmlWriter w, string ns, string part, string contentType)
    {
        w.WriteStartElement("Override", ns);
        w.WriteAttributeString("PartName", part);
        w.WriteAttributeString("ContentType", contentType);
        w.WriteEndElement();
    }

    private static void Relationship(XmlWriter w, string id, string type, string target)
    {
        w.WriteStartElement("Relationship", RelationshipNamespace);
        w.WriteAttributeString("Id", id);
        w.WriteAttributeString("Type", DocumentRelationshipNamespace + "/" + type);
        w.WriteAttributeString("Target", target);
        w.WriteEndElement();
    }

    /// <summary>Column width in characters: the header's length, at least what a date needs, at most 60.</summary>
    private static double ColumnWidth(XlsxColumn column)
    {
        var minimum = column.Format switch
        {
            XlsxColumnFormat.Date => 11,
            XlsxColumnFormat.DateTime => 20,
            _ => 8,
        };

        // Bold text is a little wider; two characters of margin.
        return Math.Clamp((column.Header.Length * 1.1) + 2, minimum, 60);
    }

    private void WriteStart(IReadOnlyList<XlsxColumn> columns, long dataRows)
    {
        _writer.WriteStartDocument(true);
        _writer.WriteStartElement(new Worksheet());
        var last = _letters[^1] + (dataRows + 1).ToString(CultureInfo.InvariantCulture);
        _writer.WriteElement(new SheetDimension { Reference = "A1:" + last });
        _writer.WriteElement(new SheetViews(new SheetView(
            new Pane { VerticalSplit = 1, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen },
            new Selection { Pane = PaneValues.BottomLeft, ActiveCell = "A2", SequenceOfReferences = new ListValue<StringValue> { InnerText = "A2" } })
        {
            TabSelected = true,
            WorkbookViewId = 0,
        }));
        _writer.WriteElement(new SheetFormatProperties { DefaultRowHeight = 15 });

        _writer.WriteStartElement(new Columns());
        for (var i = 0; i < columns.Count; i++)
        {
            var index = (uint)(i + 1);
            _writer.WriteElement(new Column { Min = index, Max = index, Width = ColumnWidth(columns[i]), CustomWidth = true });
        }

        _writer.WriteEndElement();
        _writer.WriteStartElement(new SheetData());

        _rowNumber = 1;
        StartRowElement();
        for (var i = 0; i < columns.Count; i++)
        {
            // An empty header still gets a (bold) cell, so the header row is never shorter.
            TextCell(i, columns[i].Header, HeaderStyle, writeEmpty: true);
        }

        EndRow();
    }

    private void StartRowElement()
    {
        _rowText = _rowNumber.ToString(CultureInfo.InvariantCulture);
        _attributes.Clear();
        _attributes.Add(new OpenXmlAttribute("r", string.Empty, _rowText));
        _writer.WriteStartElement(_row, _attributes);
        _inRow = true;
    }

    private void CellStart(int column, string? type, uint style)
    {
        if (!_inRow)
        {
            throw new InvalidOperationException("No row is open.");
        }

        _attributes.Clear();
        _attributes.Add(new OpenXmlAttribute("r", string.Empty, string.Concat(_letters[column], _rowText)));
        if (style != 0)
        {
            _attributes.Add(new OpenXmlAttribute("s", string.Empty, style.ToString(CultureInfo.InvariantCulture)));
        }

        if (type is not null)
        {
            _attributes.Add(new OpenXmlAttribute("t", string.Empty, type));
        }

        _writer.WriteStartElement(_cell, _attributes);
    }

    private void ValueCell(int column, string? type, uint style, string value)
    {
        CellStart(column, type, style);
        _writer.WriteStartElement(_value);
        _writer.WriteString(value);
        _writer.WriteEndElement();
        _writer.WriteEndElement();
    }

    private void TextCell(int column, string text, uint style, bool writeEmpty = false)
    {
        var prepared = Prepare(text, _limits.MaxCellChars, _builder, out var cleaned, out var cut);
        CellsCleaned += cleaned ? 1 : 0;
        CellsCut += cut ? 1 : 0;
        if (prepared.Length == 0 && !writeEmpty)
        {
            return;
        }

        CellStart(column, "inlineStr", style);
        _writer.WriteStartElement(_inline);
        _attributes.Clear();
        if (prepared.Length > 0 && (char.IsWhiteSpace(prepared[0]) || char.IsWhiteSpace(prepared[^1]) || prepared.Contains('\n', StringComparison.Ordinal)))
        {
            _attributes.Add(new OpenXmlAttribute("xml", "space", XmlNamespace, "preserve"));
        }

        _writer.WriteStartElement(_text, _attributes);
        _writer.WriteString(prepared);
        _writer.WriteEndElement();
        _writer.WriteEndElement();
        _writer.WriteEndElement();
    }
}
