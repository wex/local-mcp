using System.Text.Json.Nodes;

namespace LocalMcp.Core.Contracts;

/// <summary>A result column. <see cref="Type"/> is the database's own type name, upper case (e.g. INT8, TEXT).</summary>
public sealed record ColumnInfo(string Name, string Type);

/// <summary>
/// The result shape of SPEC 6, serialised with snake_case property names.
/// </summary>
/// <remarks>
/// Each row is a JSON object keyed by column name, with values already mapped by the
/// SPEC 6 type mapping. When two columns share a name, the query pipeline renames the
/// later ones <c>name_2</c>, <c>name_3</c>, ... in both <see cref="Columns"/> and the rows.
/// </remarks>
public sealed record QueryResult(
    IReadOnlyList<ColumnInfo> Columns,
    IReadOnlyList<JsonObject> Rows,
    int RowCount,
    bool Truncated,
    long ElapsedMs);

/// <summary>Result of a writing statement.</summary>
public sealed record ExecResult(long RowsAffected, long ElapsedMs);

public enum TableKind
{
    Table,
    View,
}

/// <summary>An entry of <c>db_tables</c>. <see cref="Schema"/> is null for SQLite's main database.</summary>
public sealed record TableInfo(string? Schema, string Name, TableKind Kind);

/// <summary>A column of a table.</summary>
/// <param name="Type">
/// The declared type as the engine prints it, with length, precision and scale (e.g.
/// <c>character varying(100)</c>, <c>numeric(12,2)</c>). It may differ from
/// <see cref="ColumnInfo.Type"/> for the same column in a query result.
/// </param>
public sealed record ColumnDescription(string Name, string Type, bool Nullable, string? Default);

public sealed record ForeignKeyInfo(
    string Name,
    IReadOnlyList<string> Columns,
    string? ReferencedSchema,
    string ReferencedTable,
    IReadOnlyList<string> ReferencedColumns);

public sealed record IndexInfo(string Name, IReadOnlyList<string> Columns, bool Unique);

/// <summary>Result of <c>db_describe</c>, and one entry of <c>db_schema</c>.</summary>
public sealed record TableDescription(
    string? Schema,
    string Name,
    TableKind Kind,
    IReadOnlyList<ColumnDescription> Columns,
    IReadOnlyList<string> PrimaryKey,
    IReadOnlyList<ForeignKeyInfo> ForeignKeys,
    IReadOnlyList<IndexInfo> Indexes);

/// <summary>
/// Result of <c>db_schema</c>. When the size limit is reached whole tables are left out,
/// <see cref="Truncated"/> is true and their names are in <see cref="OmittedTables"/>.
/// </summary>
public sealed record SchemaResult(
    IReadOnlyList<TableDescription> Tables,
    bool Truncated,
    IReadOnlyList<string> OmittedTables);
