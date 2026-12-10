using System.Globalization;
using DuckDB.NET.Data;

namespace LocalMcp.Core.Workspace;

/// <summary>Quoting and small helpers for SQL the app itself builds (never agent SQL).</summary>
internal static class DuckDbSql
{
    /// <summary>Catalog name DuckDB gives the workspace file (its file name without extension).</summary>
    public const string Catalog = "workspace";

    /// <summary>File name of a workspace database inside its directory.</summary>
    public const string FileName = Catalog + ".duckdb";

    /// <summary>
    /// Prefix of the app's own staging tables (loads, imports, exports in progress). Tables with
    /// this prefix are left out of <c>ListTablesAsync</c>.
    /// </summary>
    public const string StagingPrefix = "__local_mcp_";

    /// <summary>
    /// Prefix for every function app SQL calls: <c>system.main.count(*)</c>,
    /// <c>system.main.duckdb_tables()</c>, <c>system.main.read_csv(...)</c>.
    /// </summary>
    /// <remarks>
    /// Verified on DuckDB 1.5.6: agent SQL can create macros in the workspace with the names of
    /// built-in functions (<c>CREATE MACRO count(x) AS ...</c>, a table macro
    /// <c>duckdb_tables()</c>, <c>read_csv</c>, <c>lower</c>), and an unqualified call then runs
    /// the macro, also on a file-mode instance and inside system views such as
    /// <c>information_schema.tables</c>. A function named with the <c>system</c> catalog always
    /// resolves to the built-in (agent SQL cannot attach a catalog). Operators (<c>=</c>,
    /// <c>NOT</c>) are not looked up as macros.
    /// </remarks>
    public const string System = "system.main.";

    public static string Identifier(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary><c>"workspace"."main"."name"</c>: app SQL always names the catalog, so an agent's <c>USE</c> or <c>search_path</c> cannot redirect it.</summary>
    public static string MainTable(string name) => Catalog + ".main." + Identifier(name);

    public static string Table(string schema, string name) => Catalog + "." + Identifier(schema) + "." + Identifier(name);

    public static string NewStagingName(string purpose) =>
        StagingPrefix + purpose + "_" + Guid.NewGuid().ToString("N");

    public static void Execute(DuckDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // App-built SQL: identifiers and literals are quoted by this class.
        command.CommandText = sql;
#pragma warning restore CA2100
        command.ExecuteNonQuery();
    }

    public static long ScalarLong(DuckDBConnection connection, string sql, params object?[] parameters)
    {
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // App-built SQL: identifiers and literals are quoted by this class.
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var p in parameters)
        {
            command.Parameters.Add(new DuckDBParameter(p ?? DBNull.Value));
        }

        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>A byte count as a DuckDB memory setting (whole KiB, at least 1).</summary>
    public static string Memory(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, bytes / 1024)}KiB");
}
