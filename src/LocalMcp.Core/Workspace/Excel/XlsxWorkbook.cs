using System.Globalization;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace.Excel;

/// <summary>What a cell holds, after its type, shared string and number format are applied.</summary>
internal enum XlsxValueKind
{
    Empty,
    Text,
    Number,
    Boolean,
    Date,
}

/// <summary>One cell of a row: its 1-based column and value. A boolean is <see cref="Number"/> 1 or 0.</summary>
internal readonly record struct XlsxCell(int Column, XlsxValueKind Kind, string? Text, double Number, DateTime Date);

/// <summary>A worksheet chosen by <see cref="XlsxWorkbook.Sheet"/>.</summary>
internal sealed record XlsxSheet(string Name, WorksheetPart Part);

/// <summary>
/// An Excel workbook opened read-only for import (WP 8D). The Open XML SDK opens the package
/// (after <see cref="XlsxPackageCheck"/>) and finds the parts; the workbook, styles,
/// shared-strings and sheet XML are read with a forward-only <see cref="XmlReader"/> over each
/// part, so a sheet streams row by row and no part is loaded whole.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Nothing in the workbook is evaluated or followed: formulas are read as the value Excel
/// cached when it saved the file (a formula without one is an empty cell); external links,
/// macros (a macro-enabled workbook is refused), embedded objects, comments, drawings and
/// external relationships are never opened. The SDK records external relationships without
/// resolving them.</item>
/// <item>XML: DTDs are refused (here and, verified, in the SDK's own reading of the content
/// types and relationships), no resolver, and each part is capped at
/// <see cref="XlsxLimits.MaxEntryBytes"/> characters. Text is read in chunks and refused past
/// <see cref="XlsxLimits.MaxCellChars"/>, so one huge cell is never held whole.</item>
/// <item>Cell types: shared strings (<c>t="s"</c>), inline strings, formula strings
/// (<c>t="str"</c>), booleans, ISO dates (<c>t="d"</c>), errors (empty) and numbers; a number
/// whose cell format is a date or time format (<see cref="NumberFormats"/>) is a date, in the
/// 1900 or 1904 date system the workbook uses. Empty text is an empty cell. Excel's
/// <c>_xHHHH_</c> escapes in text are decoded. Phonetic runs are left out of text.</item>
/// <item>Rows must come in increasing order and cells within a row in increasing columns, as
/// Excel writes them; anything else is refused as damaged.</item>
/// </list>
/// </remarks>
internal sealed class XlsxWorkbook : IDisposable
{
    private const string MainNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string StrictMainNamespace = "http://purl.oclc.org/ooxml/spreadsheetml/main";
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRelationshipNamespace = "http://purl.oclc.org/ooxml/officeDocument/relationships";
    private const int MaxShownSheets = 20;

    private readonly SpreadsheetDocument _document;
    private readonly WorkbookPart _workbookPart;
    private readonly XlsxLimits _limits;
    private readonly List<(string Name, string Id)> _sheets;
    private readonly bool _date1904;
    private readonly char[] _chunk = new char[4096];
    private readonly StringBuilder _text = new();
    private bool[]? _dateStyles;
    private List<string>? _sharedStrings;

    private XlsxWorkbook(SpreadsheetDocument document, WorkbookPart workbookPart, XlsxLimits limits, List<(string Name, string Id)> sheets, bool date1904)
    {
        _document = document;
        _workbookPart = workbookPart;
        _limits = limits;
        _sheets = sheets;
        _date1904 = date1904;
    }

    /// <summary>The sheets in workbook order.</summary>
    public IReadOnlyList<string> SheetNames => _sheets.Select(s => s.Name).ToList();

    /// <summary>
    /// Checks and opens the workbook in <paramref name="stream"/> (seekable, kept open by the
    /// caller). Every refusal is <see cref="ErrorCode.Usage"/>.
    /// </summary>
    public static XlsxWorkbook Open(Stream stream, XlsxLimits limits)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(limits);
        XlsxPackageCheck.Check(stream, limits);

        SpreadsheetDocument document;
        try
        {
            document = SpreadsheetDocument.Open(stream, false, new OpenSettings { AutoSave = false, MaxCharactersInPart = limits.MaxEntryBytes });
        }
        catch (Exception ex) when (IsOpenFailure(ex))
        {
            throw NotReadable(ex);
        }

        try
        {
            if (document.DocumentType is not (SpreadsheetDocumentType.Workbook or SpreadsheetDocumentType.Template))
            {
                throw Refused("The workbook is macro-enabled (.xlsm) or an add-in. Macros are never run, but such files are not imported: save it as an .xlsx (Excel Workbook) file first.");
            }

            var workbookPart = document.WorkbookPart ?? throw NotReadable(null);
            var (sheets, date1904) = ReadWorkbook(workbookPart, limits);
            if (sheets.Count == 0)
            {
                throw Refused("The workbook has no sheets.");
            }

            return new XlsxWorkbook(document, workbookPart, limits, sheets, date1904);
        }
        catch (Exception ex) when (IsOpenFailure(ex))
        {
            document.Dispose();
            throw NotReadable(ex);
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <summary>The sheet named <paramref name="name"/> (case-insensitive), or the first sheet when null.</summary>
    public XlsxSheet Sheet(string? name)
    {
        var chosen = name is null
            ? _sheets[0]
            : _sheets.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (chosen.Name is null)
        {
            var shown = string.Join(", ", _sheets.Take(MaxShownSheets).Select(s => "'" + Shown(s.Name) + "'"));
            var more = _sheets.Count > MaxShownSheets ? string.Create(CultureInfo.InvariantCulture, $" and {_sheets.Count - MaxShownSheets} more") : string.Empty;
            throw Refused($"The workbook has no sheet named '{Shown(name!)}'. Its sheets: {shown}{more}.");
        }

        OpenXmlPart? part;
        try
        {
            part = _workbookPart.GetPartById(chosen.Id);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            part = null;
        }

        return part switch
        {
            WorksheetPart worksheet => new XlsxSheet(chosen.Name, worksheet),
            null => throw Refused($"The workbook is damaged: the sheet '{Shown(chosen.Name)}' has no content."),
            _ => throw Refused($"'{Shown(chosen.Name)}' is a chart sheet or another kind of sheet without cells. Name a worksheet with 'sheet'."),
        };
    }

    /// <summary>
    /// Streams the rows of <paramref name="sheet"/> in order, each as its non-empty cells by
    /// column (the list is reused between calls). Rows without any value are not reported.
    /// </summary>
    public void ReadRows(XlsxSheet sheet, Action<int, List<XlsxCell>> onRow, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(onRow);
        try
        {
            _dateStyles ??= ReadStyles();
            _sharedStrings ??= ReadSharedStrings(cancellationToken);
            ReadSheet(sheet.Part, onRow, cancellationToken);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            throw NotReadable(ex);
        }
    }

    public void Dispose() => _document.Dispose();

    internal static LocalMcpException Refused(string message, Exception? inner = null) => new(ErrorCode.Usage, message, inner);

    /// <summary>
    /// Days since Excel's epoch as a timestamp, or null outside the dates Excel can show. In the
    /// 1900 system Excel counts a 29 February 1900 that never was, so serials before 60 are one
    /// day off against OLE dates; serial 60 becomes 28 February.
    /// </summary>
    internal static DateTime? FromSerial(double serial, bool date1904)
    {
        if (double.IsNaN(serial) || serial < 0 || serial >= 2958466)
        {
            return null;
        }

        var oa = date1904 ? serial + 1462 : serial < 60 ? serial + 1 : serial;
        return oa >= 2958466 ? null : DateTime.FromOADate(oa);
    }

    /// <summary>What the SDK and the zip reader throw for a file they cannot open.</summary>
    private static bool IsOpenFailure(Exception ex) =>
        IsReadFailure(ex) || ex is NotSupportedException or InvalidOperationException or ArgumentException;

    /// <summary>
    /// What reading a part throws for bad content. Narrow on purpose: whatever the row callback
    /// throws (the table writer's errors) passes through unchanged.
    /// </summary>
    private static bool IsReadFailure(Exception ex) =>
        ex is XmlException or InvalidDataException or OpenXmlPackageException or FileFormatException or IOException;

    private static LocalMcpException NotReadable(Exception? ex) => ex switch
    {
        XmlException x when x.Message.Contains("MaxCharactersInDocument", StringComparison.Ordinal) =>
            Refused("A part of the workbook is larger than an import accepts.", x),
        XmlException x => Refused($"The workbook has XML that cannot be read: {x.Message}", x),
        InvalidDataException => Refused("The workbook is damaged: a part could not be unpacked.", ex),
        _ => Refused("The file cannot be read as an Excel .xlsx workbook.", ex),
    };

    internal static string Shown(string name) => name.Length <= 64 ? name : string.Concat(name.AsSpan(0, 64), "...");

    private static bool IsMain(XmlReader reader) =>
        reader.NamespaceURI is MainNamespace or StrictMainNamespace;

    private static bool IsElement(XmlReader reader, string localName) =>
        reader.NodeType == XmlNodeType.Element && string.Equals(reader.LocalName, localName, StringComparison.Ordinal) && IsMain(reader);

    private static bool IsEnd(XmlReader reader, string localName) =>
        reader.NodeType == XmlNodeType.EndElement && string.Equals(reader.LocalName, localName, StringComparison.Ordinal) && IsMain(reader);

    private static XmlReader OpenPart(OpenXmlPart part, XlsxLimits limits)
    {
        var stream = part.GetStream(FileMode.Open, FileAccess.Read);
        try
        {
            return XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = limits.MaxEntryBytes,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                CloseInput = true,
            });
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>The sheets (name and relationship id) and the date system, from the workbook part.</summary>
    private static (List<(string Name, string Id)> Sheets, bool Date1904) ReadWorkbook(WorkbookPart part, XlsxLimits limits)
    {
        var sheets = new List<(string, string)>();
        var date1904 = false;
        using var reader = OpenPart(part, limits);
        while (reader.Read())
        {
            if (IsElement(reader, "workbookPr"))
            {
                date1904 = reader.GetAttribute("date1904") is "1" or "true";
            }
            else if (IsElement(reader, "sheet"))
            {
                var name = reader.GetAttribute("name");
                var id = reader.GetAttribute("id", RelationshipNamespace) ?? reader.GetAttribute("id", StrictRelationshipNamespace);
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(id))
                {
                    throw Refused("The workbook is damaged: a sheet has no name or no content.");
                }

                if (sheets.Count >= limits.MaxEntries)
                {
                    throw Refused($"The workbook has more sheets than an import accepts ({limits.MaxEntries}).");
                }

                sheets.Add((name, id));
            }
        }

        return (sheets, date1904);
    }

    /// <summary>For each cell format (<c>cellXfs</c>, by index), whether its number format is a date.</summary>
    private bool[] ReadStyles()
    {
        if (_workbookPart.WorkbookStylesPart is not { } stylesPart)
        {
            return [];
        }

        var custom = new Dictionary<uint, bool>();
        var formats = new List<uint>();
        var inCellFormats = false;
        using (var reader = OpenPart(stylesPart, _limits))
        {
            while (reader.Read())
            {
                if (IsElement(reader, "numFmt"))
                {
                    if (TryUInt(reader.GetAttribute("numFmtId"), out var id))
                    {
                        custom[id] = NumberFormats.IsDateFormat(reader.GetAttribute("formatCode"));
                    }
                }
                else if (IsElement(reader, "cellXfs"))
                {
                    inCellFormats = !reader.IsEmptyElement;
                }
                else if (IsEnd(reader, "cellXfs"))
                {
                    inCellFormats = false;
                }
                else if (inCellFormats && IsElement(reader, "xf"))
                {
                    if (formats.Count >= _limits.MaxCellFormats)
                    {
                        throw Refused($"The workbook has more cell formats than an import accepts ({_limits.MaxCellFormats}).");
                    }

                    formats.Add(TryUInt(reader.GetAttribute("numFmtId"), out var id) ? id : 0);
                }
            }
        }

        // A format the workbook defines wins over the built-in one with that id.
        return [.. formats.Select(id => custom.TryGetValue(id, out var isDate) ? isDate : NumberFormats.IsBuiltInDate(id))];
    }

    private List<string> ReadSharedStrings(CancellationToken cancellationToken)
    {
        var strings = new List<string>();
        if (_workbookPart.SharedStringTablePart is not { } part)
        {
            return strings;
        }

        long chars = 0;
        using var reader = OpenPart(part, _limits);
        while (reader.Read())
        {
            if (!IsElement(reader, "si"))
            {
                continue;
            }

            if (strings.Count >= _limits.MaxSharedStrings)
            {
                throw Refused(string.Create(CultureInfo.InvariantCulture, $"The workbook has more shared strings than an import accepts ({_limits.MaxSharedStrings:N0})."));
            }

            var text = ReadRichText(reader, "si");
            chars += text.Length;
            if (chars > _limits.MaxSharedStringChars)
            {
                throw Refused(string.Create(CultureInfo.InvariantCulture, $"The workbook's shared strings hold more text than an import accepts ({_limits.MaxSharedStringChars:N0} characters)."));
            }

            strings.Add(text);
            if (strings.Count % 65536 == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return strings;
    }

    private void ReadSheet(WorksheetPart part, Action<int, List<XlsxCell>> onRow, CancellationToken cancellationToken)
    {
        var cells = new List<XlsxCell>();
        var inSheetData = false;
        var rowIndex = 0;
        var inRow = false;
        var inCell = false;
        var column = 0;
        string? type = null;
        uint style = 0;
        string? value = null;
        string? inline = null;

        using var reader = OpenPart(part, _limits);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (!IsMain(reader))
                {
                    continue;
                }

                switch (reader.LocalName)
                {
                    case "sheetData":
                        inSheetData = !reader.IsEmptyElement;
                        break;
                    case "row" when inSheetData && !inRow:
                        rowIndex = NextRow(reader.GetAttribute("r"), rowIndex);
                        if ((rowIndex & 0x3FF) == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        cells.Clear();
                        column = 0;
                        if (reader.IsEmptyElement)
                        {
                            Report(onRow, rowIndex, cells);
                        }
                        else
                        {
                            inRow = true;
                        }

                        break;
                    case "c" when inRow && !inCell:
                        column = NextColumn(reader.GetAttribute("r"), column);
                        type = reader.GetAttribute("t");
                        style = TryUInt(reader.GetAttribute("s"), out var s) ? s : 0;
                        value = null;
                        inline = null;
                        if (reader.IsEmptyElement)
                        {
                            AddCell(cells, column, type, style, value, inline);
                        }
                        else
                        {
                            inCell = true;
                        }

                        break;
                    case "v" when inCell:
                        value = ReadText(reader);
                        break;
                    case "is" when inCell:
                        inline = ReadRichText(reader, "is");
                        break;
                    default:
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && IsMain(reader))
            {
                switch (reader.LocalName)
                {
                    case "c" when inCell:
                        inCell = false;
                        AddCell(cells, column, type, style, value, inline);
                        break;
                    case "row" when inRow:
                        inRow = false;
                        Report(onRow, rowIndex, cells);
                        break;
                    case "sheetData":
                        return;
                    default:
                        break;
                }
            }
        }
    }

    private static void Report(Action<int, List<XlsxCell>> onRow, int rowIndex, List<XlsxCell> cells)
    {
        if (cells.Count > 0)
        {
            onRow(rowIndex, cells);
        }
    }

    private int NextRow(string? reference, int previous)
    {
        int row;
        if (reference is null)
        {
            row = previous + 1;
        }
        else if (!int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out row) || row < 1)
        {
            throw Refused("The workbook is damaged: a row has an invalid number.");
        }

        if (row > _limits.MaxRows)
        {
            throw Refused(string.Create(CultureInfo.InvariantCulture, $"The sheet has more rows than an import accepts ({_limits.MaxRows:N0})."));
        }

        if (row <= previous)
        {
            throw Refused("The workbook is damaged: its rows are not in order.");
        }

        return row;
    }

    private int NextColumn(string? reference, int previous)
    {
        var column = 0;
        if (reference is null)
        {
            column = previous + 1;
        }
        else
        {
            var i = 0;
            while (i < reference.Length && char.IsAsciiLetter(reference[i]))
            {
                column = (column * 26) + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
                i++;
                if (column > _limits.MaxColumns)
                {
                    throw TooManyColumns();
                }
            }

            if (i == 0)
            {
                throw Refused("The workbook is damaged: a cell has an invalid reference.");
            }
        }

        if (column > _limits.MaxColumns)
        {
            throw TooManyColumns();
        }

        if (column <= previous)
        {
            throw Refused("The workbook is damaged: the cells of a row are not in order.");
        }

        return column;
    }

    private LocalMcpException TooManyColumns() =>
        Refused(string.Create(CultureInfo.InvariantCulture, $"The sheet has more columns than an import accepts ({_limits.MaxColumns:N0})."));

    private void AddCell(List<XlsxCell> cells, int column, string? type, uint style, string? value, string? inline)
    {
        var cell = type switch
        {
            "s" => SharedString(column, value),
            "inlineStr" => Text(column, inline ?? value),
            "str" => Text(column, value),
            "b" => value switch
            {
                "1" or "true" => new XlsxCell(column, XlsxValueKind.Boolean, null, 1, default),
                "0" or "false" => new XlsxCell(column, XlsxValueKind.Boolean, null, 0, default),
                _ => Text(column, value),
            },
            "e" => default,
            "d" => IsoDate(column, value),
            _ => Number(column, style, value),
        };

        if (cell.Kind != XlsxValueKind.Empty)
        {
            cells.Add(cell);
        }
    }

    private XlsxCell SharedString(int column, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return default;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= _sharedStrings!.Count)
        {
            throw Refused("The workbook is damaged: a cell refers to a shared string that does not exist.");
        }

        return Text(column, _sharedStrings[index]);
    }

    private static XlsxCell Text(int column, string? text) =>
        string.IsNullOrEmpty(text) ? default : new XlsxCell(column, XlsxValueKind.Text, Unescape(text), 0, default);

    /// <summary>
    /// Decodes Excel's <c>_xHHHH_</c> escapes in text, as Excel shows them (<c>_x005F_</c> is an
    /// underscore, so <c>_x005F_x0041_</c> is the literal <c>_x0041_</c>). An escape of U+0000
    /// or of half a surrogate pair stays as written.
    /// </summary>
    internal static string Unescape(string text)
    {
        var at = XlsxSheetWriter.FindEscape(text, 0);
        if (at < 0)
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var from = 0;
        while (at >= 0)
        {
            var code = (char)int.Parse(text.AsSpan(at + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (code == '\0' || char.IsSurrogate(code))
            {
                result.Append(text, from, at + 7 - from);
            }
            else
            {
                result.Append(text, from, at - from).Append(code);
            }

            from = at + 7;
            at = XlsxSheetWriter.FindEscape(text, from);
        }

        return result.Append(text, from, text.Length - from).ToString();
    }

    private static XlsxCell IsoDate(int column, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return default;
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? new XlsxCell(column, XlsxValueKind.Date, null, 0, DateTime.SpecifyKind(date, DateTimeKind.Unspecified))
            : Text(column, value);
    }

    private XlsxCell Number(int column, uint style, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return default;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            return Text(column, value);
        }

        if (style < _dateStyles!.Length && _dateStyles[style] && FromSerial(number, _date1904) is { } date)
        {
            return new XlsxCell(column, XlsxValueKind.Date, null, number, date);
        }

        return new XlsxCell(column, XlsxValueKind.Number, null, number, default);
    }

    /// <summary>
    /// The text of the element the reader is on (<c>v</c> or <c>t</c>), read in chunks and
    /// refused past <see cref="XlsxLimits.MaxCellChars"/>. Leaves the reader on its end tag.
    /// </summary>
    private string ReadText(XmlReader reader)
    {
        _text.Clear();
        AppendText(reader);
        return _text.ToString();
    }

    private void AppendText(XmlReader reader)
    {
        if (reader.IsEmptyElement)
        {
            return;
        }

        var depth = reader.Depth;
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    if (reader.CanReadValueChunk)
                    {
                        int read;
                        while ((read = reader.ReadValueChunk(_chunk, 0, _chunk.Length)) > 0)
                        {
                            Append(_chunk.AsSpan(0, read));
                        }
                    }
                    else
                    {
                        Append(reader.Value);
                    }

                    break;
                case XmlNodeType.EndElement when reader.Depth == depth:
                    return;
                default:
                    break;
            }
        }
    }

    private void Append(ReadOnlySpan<char> chars)
    {
        if (_text.Length + chars.Length > _limits.MaxCellChars)
        {
            throw Refused(string.Create(CultureInfo.InvariantCulture, $"A cell holds more text than an import accepts ({_limits.MaxCellChars:N0} characters)."));
        }

        _text.Append(chars);
    }

    /// <summary>
    /// The text of a rich text element (<c>si</c> or <c>is</c>): its <c>t</c> elements, directly
    /// or in runs, without phonetic runs (<c>rPh</c>). Leaves the reader on its end tag.
    /// </summary>
    private string ReadRichText(XmlReader reader, string element)
    {
        _text.Clear();
        if (reader.IsEmptyElement)
        {
            return string.Empty;
        }

        var phonetic = 0;
        while (reader.Read())
        {
            if (IsElement(reader, "rPh") && !reader.IsEmptyElement)
            {
                phonetic++;
            }
            else if (IsEnd(reader, "rPh"))
            {
                phonetic--;
            }
            else if (phonetic == 0 && IsElement(reader, "t"))
            {
                AppendText(reader);
            }
            else if (IsEnd(reader, element))
            {
                return _text.ToString();
            }
        }

        throw Refused("The workbook is damaged: a text ends too early.");
    }

    private static bool TryUInt(string? text, out uint value) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
