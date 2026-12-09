using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace.Loading;

/// <summary>A source column and the DuckDB column it is loaded into.</summary>
internal sealed class SourceColumn
{
    public SourceColumn(WorkspaceColumn column, (string Table, string Column)? declaredIn = null)
    {
        Column = column;
        IsJson = column.DuckDbType == "JSON";
        IsInterval = column.DuckDbType == "INTERVAL";
        DeclaredIn = declaredIn;
    }

    public WorkspaceColumn Column { get; }

    /// <summary>
    /// Set for a SQLite DECIMAL/NUMERIC column whose precision the reader does not report
    /// (Microsoft.Data.Sqlite strips "(p,s)" from the declared type): the table column to look
    /// the declared type up in.
    /// </summary>
    public (string Table, string Column)? DeclaredIn { get; }

    public bool IsJson { get; }

    public bool IsInterval { get; }

    /// <summary>
    /// Reads one value as something <see cref="IWorkspaceTableWriter.AppendRow"/> takes. The
    /// driver's <see cref="IDatabaseDriver.TryReadValue"/> goes first: it knows the engine's
    /// own types (exact numeric text, timestamps with or without offset, JSON, arrays, ...).
    /// </summary>
    public object? Read(IDatabaseDriver driver, DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        if (driver.TryReadValue(reader, ordinal, out var node))
        {
            return FromJson(node);
        }

        var raw = reader.GetValue(ordinal);
        return raw switch
        {
            char c => c.ToString(),
            string s when IsInterval => SourceColumns.IntervalText(s),
            _ => raw,
        };
    }

    private object? FromJson(JsonNode? node)
    {
        if (IsJson)
        {
            // A JSON value that is itself null stays the JSON text "null", not SQL NULL.
            return node?.ToJsonString() ?? "null";
        }

        if (node is not JsonValue value)
        {
            return node?.ToJsonString();
        }

        if (value.TryGetValue<string>(out var text))
        {
            return IsInterval ? SourceColumns.IntervalText(text) : text;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        if (value.TryGetValue<long>(out var integer))
        {
            return integer;
        }

        if (value.TryGetValue<decimal>(out var dec))
        {
            return dec;
        }

        if (value.TryGetValue<double>(out var real))
        {
            return real;
        }

        return value.ToJsonString();
    }
}

/// <summary>
/// Maps a source result's columns to DuckDB types without losing precision (SPEC 9.2).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>DECIMAL/NUMERIC keep precision and scale (from the column schema, or the declared
/// type for SQLite). DuckDB's DECIMAL stops at 38 digits: wider or unconstrained ones
/// (PostgreSQL <c>numeric</c> without a precision, MySQL DECIMAL(65,30)) are stored as their
/// exact text in VARCHAR; cast in the workspace if needed.</item>
/// <item>Timestamps with a zone (PostgreSQL timestamptz) become TIMESTAMPTZ, without
/// (timestamp, MySQL DATETIME and TIMESTAMP, which MySQL shows in the session time zone)
/// TIMESTAMP. SQLite stores text: TIMESTAMP unless the declared type says TIMESTAMPTZ or
/// WITH TIME ZONE; a value with an offset in a TIMESTAMP column is stored as UTC, as DuckDB's
/// own cast does.</item>
/// <item>Integers keep their width and signedness, floats their size; bool, text, blob, uuid,
/// date and time map one to one. PostgreSQL interval and MySQL TIME (a duration) become
/// INTERVAL; timetz becomes TIME WITH TIME ZONE.</item>
/// <item>Values the driver maps to JSON (jsonb, json, arrays, hstore, records, MySQL
/// VECTOR) are stored as JSON text in DuckDB's JSON type.</item>
/// <item>Other engine-specific types (inet, macaddr, bit strings, ranges, geometric types)
/// keep the driver's text in VARCHAR.</item>
/// <item>SQLite follows its affinity rules on the declared type; a column without one (an
/// expression) takes the type of the first row's value.</item>
/// </list>
/// </remarks>
internal static partial class SourceColumns
{
    private const int MaxDuckDbPrecision = 38;

    public static IReadOnlyList<SourceColumn> Map(IDatabaseDriver driver, DbDataReader reader)
    {
        var schema = TryGetSchema(reader);
        var names = UniqueNames(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList());
        var result = new List<SourceColumn>(reader.FieldCount);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var engineType = SafeTypeName(driver, reader, i);
            var fieldType = SafeFieldType(reader, i);
            var column = schema is not null && i < schema.Count ? schema[i] : null;
            var duckType = MapType(driver.Kind, engineType, fieldType, column?.NumericPrecision, column?.NumericScale);
            (string, string)? declaredIn = null;
            if (driver.Kind == DatabaseKind.Sqlite
                && IsSqliteDecimal(engineType)
                && !engineType.Contains('(', StringComparison.Ordinal)
                && column is { NumericPrecision: not > 0, BaseTableName: { Length: > 0 } table, BaseColumnName: { Length: > 0 } baseColumn })
            {
                declaredIn = (table, baseColumn);
            }

            result.Add(new SourceColumn(new WorkspaceColumn(names[i], duckType), declaredIn));
        }

        return result;
    }

    /// <summary>The column mapped again with its full declared SQLite type, e.g. <c>DECIMAL(18,4)</c>.</summary>
    public static SourceColumn WithDeclaredType(SourceColumn column, string declaredType) =>
        new(new WorkspaceColumn(column.Column.Name, MapSqlite(declaredType.Trim().ToUpperInvariant(), typeof(object), null, null)));

    private static bool IsSqliteDecimal(string declared) =>
        declared.Contains("DEC", StringComparison.OrdinalIgnoreCase) || declared.Contains("NUMERIC", StringComparison.OrdinalIgnoreCase);

    /// <summary>The DuckDB type for one source column (see the class remarks).</summary>
    public static string MapType(DatabaseKind kind, string engineType, Type fieldType, int? precision, int? scale)
    {
        var name = (engineType ?? string.Empty).Trim().ToUpperInvariant();
        if (kind == DatabaseKind.Sqlite)
        {
            return MapSqlite(name, fieldType, precision, scale);
        }

        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            return "JSON";
        }

        var baseName = BaseName(name);
        switch (baseName)
        {
            case "JSON" or "JSONB" or "HSTORE" or "RECORD" or "VECTOR":
                return "JSON";
            case "NUMERIC" or "DECIMAL" or "DEC" or "NEWDECIMAL" or "FIXED":
                return Decimal(precision, scale, name);
            case "MONEY":
                // PostgreSQL money: a 64-bit count of cents (with the usual 2 fraction digits).
                return "DECIMAL(22,4)";
            case "BOOL" or "BOOLEAN":
                return "BOOLEAN";
            case "TINYINT":
                return name.Contains("UNSIGNED", StringComparison.Ordinal) ? "UTINYINT" : FromClr(fieldType, precision, scale);
            case "INT2" or "SMALLINT":
                return name.Contains("UNSIGNED", StringComparison.Ordinal) ? "USMALLINT" : "SMALLINT";
            case "INT4" or "INT" or "INTEGER" or "MEDIUMINT":
                return name.Contains("UNSIGNED", StringComparison.Ordinal) ? "UINTEGER" : "INTEGER";
            case "INT8" or "BIGINT":
                return name.Contains("UNSIGNED", StringComparison.Ordinal) ? "UBIGINT" : "BIGINT";
            case "OID" or "XID" or "CID" or "REGPROC" or "REGCLASS" or "REGTYPE":
                return "UINTEGER";
            case "YEAR":
                return "SMALLINT";
            case "FLOAT4" or "REAL":
                return "FLOAT";
            case "FLOAT8" or "DOUBLE" or "DOUBLE PRECISION":
                return "DOUBLE";
            case "FLOAT":
                return kind == DatabaseKind.MySql ? "FLOAT" : FromClr(fieldType, precision, scale);
            case "TEXT" or "VARCHAR" or "CHAR" or "BPCHAR" or "NAME" or "CITEXT" or "XML" or "TINYTEXT" or "MEDIUMTEXT" or "LONGTEXT" or "ENUM" or "SET" or "CHARACTER" or "CHARACTER VARYING":
                return "VARCHAR";
            case "BYTEA" or "BLOB" or "TINYBLOB" or "MEDIUMBLOB" or "LONGBLOB" or "BINARY" or "VARBINARY" or "GEOMETRY":
                return "BLOB";
            case "UUID":
                return "UUID";
            case "DATE":
                return "DATE";
            case "TIME":
                // MySQL TIME is a duration (-838:59:59 to 838:59:59), not a time of day.
                return kind == DatabaseKind.MySql ? "INTERVAL" : "TIME";
            case "TIMETZ" or "TIME WITH TIME ZONE":
                return "TIME WITH TIME ZONE";
            case "TIMESTAMPTZ" or "TIMESTAMP WITH TIME ZONE":
                return "TIMESTAMP WITH TIME ZONE";
            case "TIMESTAMP" or "DATETIME" or "TIMESTAMP WITHOUT TIME ZONE":
                return "TIMESTAMP";
            case "INTERVAL":
                return "INTERVAL";
            case "BIT" when kind == DatabaseKind.MySql:
                return "UBIGINT";
            case "INET" or "CIDR" or "MACADDR" or "MACADDR8" or "BIT" or "VARBIT" or "TSVECTOR" or "TSQUERY":
                return "VARCHAR";
            default:
                return FromClr(fieldType, precision, scale);
        }
    }

    /// <summary>
    /// An ISO 8601 duration as the PostgreSQL driver prints it (<c>P1Y2M3DT4H5M6.5S</c>, each
    /// part signed) in DuckDB's interval syntax; other text is returned unchanged.
    /// </summary>
    public static string IntervalText(string text)
    {
        var match = IsoDuration().Match(text.Trim());
        if (!match.Success)
        {
            return text;
        }

        var parts = new StringBuilder();
        Add(parts, match.Groups["y"], "years");
        Add(parts, match.Groups["mo"], "months");
        Add(parts, match.Groups["d"], "days");
        Add(parts, match.Groups["h"], "hours");
        Add(parts, match.Groups["mi"], "minutes");
        Add(parts, match.Groups["s"], "seconds");
        return parts.Length == 0 ? "0 seconds" : parts.ToString();
    }

    /// <summary>Approximate in-memory size of a value, for <see cref="LoadLimits.MaxBytes"/>.</summary>
    public static long SizeOf(object? value) => value switch
    {
        null => 0,
        string s => Encoding.UTF8.GetByteCount(s),
        byte[] bytes => bytes.LongLength,
        decimal or Guid or BigInteger => 16,
        _ => 8,
    };

    private static string MapSqlite(string declared, Type fieldType, int? precision, int? scale)
    {
        if (declared.Length == 0)
        {
            return FromClr(fieldType, null, null);
        }

        // SQLite's affinity rules (https://sqlite.org/datatype3.html), refined where the
        // declared name says more.
        if (declared.Contains("BOOL", StringComparison.Ordinal))
        {
            return "BOOLEAN";
        }

        if (IsSqliteDecimal(declared))
        {
            var match = PrecisionScale().Match(declared);
            if (match.Success)
            {
                return Decimal(
                    int.Parse(match.Groups["p"].Value, CultureInfo.InvariantCulture),
                    match.Groups["s"].Success ? int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) : 0,
                    declared);
            }

            // SQLite keeps such values as INTEGER or REAL (8-byte float) anyway.
            return precision is > 0 ? Decimal(precision, scale, declared) : "DOUBLE";
        }

        if (declared.Contains("INT", StringComparison.Ordinal))
        {
            return "BIGINT";
        }

        if (declared.Contains("JSON", StringComparison.Ordinal))
        {
            return "JSON";
        }

        if (declared.Contains("UUID", StringComparison.Ordinal) || declared.Contains("GUID", StringComparison.Ordinal))
        {
            return "UUID";
        }

        if (declared.Contains("CHAR", StringComparison.Ordinal) || declared.Contains("CLOB", StringComparison.Ordinal) || declared.Contains("TEXT", StringComparison.Ordinal))
        {
            return "VARCHAR";
        }

        if (declared.Contains("BLOB", StringComparison.Ordinal))
        {
            return "BLOB";
        }

        if (declared.Contains("REAL", StringComparison.Ordinal) || declared.Contains("FLOA", StringComparison.Ordinal) || declared.Contains("DOUB", StringComparison.Ordinal))
        {
            return "DOUBLE";
        }

        if (declared.Contains("TIMESTAMPTZ", StringComparison.Ordinal) || declared.Contains("WITH TIME ZONE", StringComparison.Ordinal))
        {
            return "TIMESTAMP WITH TIME ZONE";
        }

        if (declared.Contains("DATETIME", StringComparison.Ordinal) || declared.Contains("TIMESTAMP", StringComparison.Ordinal))
        {
            return "TIMESTAMP";
        }

        if (declared.StartsWith("DATE", StringComparison.Ordinal))
        {
            return "DATE";
        }

        if (declared.StartsWith("TIME", StringComparison.Ordinal))
        {
            return "TIME";
        }

        return FromClr(fieldType, null, null);
    }

    private static string FromClr(Type type, int? precision, int? scale) => type switch
    {
        _ when type == typeof(bool) => "BOOLEAN",
        _ when type == typeof(sbyte) => "TINYINT",
        _ when type == typeof(byte) => "UTINYINT",
        _ when type == typeof(short) => "SMALLINT",
        _ when type == typeof(ushort) => "USMALLINT",
        _ when type == typeof(int) => "INTEGER",
        _ when type == typeof(uint) => "UINTEGER",
        _ when type == typeof(long) => "BIGINT",
        _ when type == typeof(ulong) => "UBIGINT",
        _ when type == typeof(BigInteger) || type == typeof(Int128) => "HUGEINT",
        _ when type == typeof(UInt128) => "UHUGEINT",
        _ when type == typeof(float) => "FLOAT",
        _ when type == typeof(double) => "DOUBLE",
        _ when type == typeof(decimal) => Decimal(precision, scale, string.Empty),
        _ when type == typeof(byte[]) => "BLOB",
        _ when type == typeof(Guid) => "UUID",
        _ when type == typeof(DateTime) => "TIMESTAMP",
        _ when type == typeof(DateTimeOffset) => "TIMESTAMP WITH TIME ZONE",
        _ when type == typeof(DateOnly) => "DATE",
        _ when type == typeof(TimeOnly) => "TIME",
        _ when type == typeof(TimeSpan) => "INTERVAL",
        _ => "VARCHAR",
    };

    /// <summary>DECIMAL(p,s) when DuckDB can hold it; otherwise VARCHAR with the exact text.</summary>
    private static string Decimal(int? precision, int? scale, string declared)
    {
        if (precision is not > 0)
        {
            var match = PrecisionScale().Match(declared);
            if (match.Success)
            {
                precision = int.Parse(match.Groups["p"].Value, CultureInfo.InvariantCulture);
                scale = match.Groups["s"].Success ? int.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture) : 0;
            }
        }

        return precision is > 0 and <= MaxDuckDbPrecision && (scale ?? 0) is var s && s >= 0 && s <= precision
            ? string.Create(CultureInfo.InvariantCulture, $"DECIMAL({precision},{s})")
            : "VARCHAR";
    }

    private static string BaseName(string name)
    {
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        var head = paren < 0 ? name : name[..paren].TrimEnd() + name[(name.IndexOf(')', paren) + 1)..];
        return head.Replace(" UNSIGNED", string.Empty, StringComparison.Ordinal).Replace(" ZEROFILL", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static ReadOnlyCollection<DbColumn>? TryGetSchema(DbDataReader reader)
    {
        try
        {
            return reader.CanGetColumnSchema() ? reader.GetColumnSchema() : null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
    }

    private static string SafeTypeName(IDatabaseDriver driver, DbDataReader reader, int ordinal)
    {
        try
        {
            return driver.GetColumnTypeName(reader, ordinal);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or IndexOutOfRangeException)
        {
            return string.Empty;
        }
    }

    private static Type SafeFieldType(DbDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetFieldType(ordinal);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or IndexOutOfRangeException)
        {
            return typeof(object);
        }
    }

    /// <summary>DuckDB column names are case-insensitive: later duplicates become name_2, ...; empty names column_N.</summary>
    private static List<string> UniqueNames(List<string> names)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(names.Count);
        for (var i = 0; i < names.Count; i++)
        {
            var name = string.IsNullOrWhiteSpace(names[i]) ? string.Create(CultureInfo.InvariantCulture, $"column_{i + 1}") : names[i];
            var candidate = name;
            for (var n = 2; !used.Add(candidate); n++)
            {
                candidate = string.Create(CultureInfo.InvariantCulture, $"{name}_{n}");
            }

            result.Add(candidate);
        }

        return result;
    }

    private static void Add(StringBuilder parts, Group group, string unit)
    {
        if (!group.Success)
        {
            return;
        }

        if (parts.Length > 0)
        {
            parts.Append(' ');
        }

        parts.Append(group.Value).Append(' ').Append(unit);
    }

    [GeneratedRegex(@"\(\s*(?<p>\d+)\s*(,\s*(?<s>\d+)\s*)?\)")]
    private static partial Regex PrecisionScale();

    [GeneratedRegex(@"^P(?:(?<y>-?\d+)Y)?(?:(?<mo>-?\d+)M)?(?:(?<d>-?\d+)D)?(?:T(?:(?<h>-?\d+)H)?(?:(?<mi>-?\d+)M)?(?:(?<s>-?\d+(?:\.\d+)?)S)?)?$")]
    private static partial Regex IsoDuration();
}
