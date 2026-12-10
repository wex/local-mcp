using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace.Excel;

/// <summary>
/// Turns one worksheet into a workspace table in two passes over the sheet XML (WP 8D): the
/// first finds the header, the columns and their types; the second appends the rows. Two
/// passes keep memory flat however long the sheet is; reading is cheap next to writing.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The first row with any value is the header. A header cell that is empty gives
/// <c>column_N</c> (N the sheet column, 1 for A); names are trimmed, control characters become
/// spaces, at most 255 characters, and a name used again (case-insensitively) gets
/// <c>_2</c>, <c>_3</c>, ...</item>
/// <item>Columns that are empty in the header and in every row are left out, and so are rows
/// without any value.</item>
/// <item>Types, from all data rows: only integral numbers (within ±2^53) → BIGINT; only
/// numbers → DOUBLE; only booleans → BOOLEAN; only date- or time-formatted numbers (and ISO
/// dates) → TIMESTAMP; anything else, mixtures and empty columns → VARCHAR, with numbers,
/// booleans (TRUE/FALSE) and dates (ISO 8601) written as text.</item>
/// </list>
/// </remarks>
internal sealed class XlsxTable
{
    private const int MaxNameLength = 255;

    private readonly int _headerRow;
    private readonly int[] _positions;
    private readonly ColumnType[] _types;

    private XlsxTable(int headerRow, IReadOnlyList<WorkspaceColumn> columns, int[] positions, ColumnType[] types)
    {
        _headerRow = headerRow;
        Columns = columns;
        _positions = positions;
        _types = types;
    }

    private enum ColumnType
    {
        Varchar,
        BigInt,
        Double,
        Boolean,
        Timestamp,
    }

    public IReadOnlyList<WorkspaceColumn> Columns { get; }

    /// <summary>The first pass: header, columns and types. A sheet without any value is refused.</summary>
    public static XlsxTable Scan(XlsxWorkbook workbook, XlsxSheet sheet, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(sheet);
        var headerRow = 0;
        var header = new Dictionary<int, string>();
        var stats = new List<Stats>();
        workbook.ReadRows(
            sheet,
            (row, cells) =>
            {
                if (headerRow == 0)
                {
                    headerRow = row;
                    foreach (var cell in cells)
                    {
                        header[cell.Column] = Render(cell);
                        StatsFor(stats, cell.Column);
                    }

                    return;
                }

                foreach (var cell in cells)
                {
                    StatsFor(stats, cell.Column).Add(cell);
                }
            },
            cancellationToken);

        if (headerRow == 0)
        {
            throw XlsxWorkbook.Refused($"The sheet '{XlsxWorkbook.Shown(sheet.Name)}' has no data.");
        }

        var positions = new int[stats.Count + 1];
        Array.Fill(positions, -1);
        var names = new List<string>();
        var types = new List<ColumnType>();
        for (var column = 1; column <= stats.Count; column++)
        {
            var s = stats[column - 1];
            if (!header.TryGetValue(column, out var name) && !s.Any)
            {
                continue;
            }

            positions[column] = names.Count;
            names.Add(SafeName(name, column));
            types.Add(s.Type);
        }

        var unique = UniqueNames(names);
        var columns = unique.Select((n, i) => new WorkspaceColumn(n, TypeName(types[i]))).ToList();
        return new XlsxTable(headerRow, columns, positions, [.. types]);
    }

    /// <summary>The second pass: appends every data row to <paramref name="writer"/>.</summary>
    public void Write(XlsxWorkbook workbook, XlsxSheet sheet, IWorkspaceTableWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        ArgumentNullException.ThrowIfNull(writer);
        var values = new object?[Columns.Count];
        workbook.ReadRows(
            sheet,
            (row, cells) =>
            {
                if (row <= _headerRow)
                {
                    return;
                }

                Array.Clear(values);
                foreach (var cell in cells)
                {
                    var position = cell.Column < _positions.Length ? _positions[cell.Column] : -1;
                    if (position < 0)
                    {
                        throw XlsxWorkbook.Refused("The workbook changed while it was being imported. Try again.");
                    }

                    values[position] = Convert(cell, _types[position]);
                }

                writer.AppendRow(values);
            },
            cancellationToken);
    }

    /// <summary>A cell as text: for header names and VARCHAR columns.</summary>
    internal static string Render(XlsxCell cell) => cell.Kind switch
    {
        XlsxValueKind.Text => cell.Text!,
        XlsxValueKind.Boolean => cell.Number != 0 ? "TRUE" : "FALSE",
        XlsxValueKind.Date => cell.Date.TimeOfDay == TimeSpan.Zero
            ? cell.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : cell.Date.ToString(cell.Date.Millisecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        XlsxValueKind.Number => IsIntegral(cell.Number)
            ? ((long)cell.Number).ToString(CultureInfo.InvariantCulture)
            : cell.Number.ToString("R", CultureInfo.InvariantCulture),
        _ => string.Empty,
    };

    private static object? Convert(XlsxCell cell, ColumnType type) => type switch
    {
        ColumnType.BigInt => (long)cell.Number,
        ColumnType.Double => cell.Number,
        ColumnType.Boolean => cell.Number != 0,
        ColumnType.Timestamp => cell.Date,
        _ => Render(cell),
    };

    /// <summary>A whole number that a double holds exactly (|n| ≤ 2^53).</summary>
    private static bool IsIntegral(double n) => Math.Abs(n) <= 9007199254740992d && n == Math.Floor(n);

    private static Stats StatsFor(List<Stats> stats, int column)
    {
        while (stats.Count < column)
        {
            stats.Add(new Stats());
        }

        return stats[column - 1];
    }

    private static string TypeName(ColumnType type) => type switch
    {
        ColumnType.BigInt => "BIGINT",
        ColumnType.Double => "DOUBLE",
        ColumnType.Boolean => "BOOLEAN",
        ColumnType.Timestamp => "TIMESTAMP",
        _ => "VARCHAR",
    };

    private static string SafeName(string? header, int column)
    {
        var name = new StringBuilder(Math.Min(header?.Length ?? 0, MaxNameLength + 1));
        foreach (var c in header ?? string.Empty)
        {
            name.Append(char.IsControl(c) ? ' ' : c);
            if (name.Length > MaxNameLength * 2)
            {
                break;
            }
        }

        var trimmed = name.ToString().Trim();
        if (trimmed.Length > MaxNameLength)
        {
            trimmed = trimmed[..MaxNameLength].TrimEnd();
        }

        return trimmed.Length == 0 ? string.Create(CultureInfo.InvariantCulture, $"column_{column}") : trimmed;
    }

    /// <summary>As the loader does: DuckDB names are case-insensitive, so later duplicates become name_2, name_3, ...</summary>
    private static List<string> UniqueNames(List<string> names)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(names.Count);
        foreach (var name in names)
        {
            var candidate = name;
            for (var n = 2; !used.Add(candidate); n++)
            {
                candidate = string.Create(CultureInfo.InvariantCulture, $"{name}_{n}");
            }

            result.Add(candidate);
        }

        return result;
    }

    /// <summary>What kinds of value a column has held.</summary>
    private sealed class Stats
    {
        private bool _text;
        private bool _boolean;
        private bool _date;
        private bool _number;
        private bool _fraction;

        public bool Any => _text || _boolean || _date || _number;

        public ColumnType Type
        {
            get
            {
                var kinds = (_text ? 1 : 0) + (_boolean ? 1 : 0) + (_date ? 1 : 0) + (_number ? 1 : 0);
                if (kinds != 1 || _text)
                {
                    return ColumnType.Varchar;
                }

                return _boolean ? ColumnType.Boolean : _date ? ColumnType.Timestamp : _fraction ? ColumnType.Double : ColumnType.BigInt;
            }
        }

        public void Add(XlsxCell cell)
        {
            switch (cell.Kind)
            {
                case XlsxValueKind.Text:
                    _text = true;
                    break;
                case XlsxValueKind.Boolean:
                    _boolean = true;
                    break;
                case XlsxValueKind.Date:
                    _date = true;
                    break;
                case XlsxValueKind.Number:
                    _number = true;
                    _fraction |= !IsIntegral(cell.Number);
                    break;
                default:
                    break;
            }
        }
    }
}
