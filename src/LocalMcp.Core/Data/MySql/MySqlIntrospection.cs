using System.Globalization;
using LocalMcp.Core.Contracts;
using MySqlConnector;

namespace LocalMcp.Core.Data.MySql;

/// <summary>
/// <c>db_tables</c> and <c>db_describe</c> through information_schema. A schema is a
/// database; without one the connection's current database (<c>DATABASE()</c>) is used.
/// </summary>
internal static class MySqlIntrospection
{
    private const string SystemSchemas = "'mysql','information_schema','performance_schema','sys'";

    public static async Task<IReadOnlyList<TableInfo>> ListTablesAsync(MySqlConnection connection, string? schema, CancellationToken cancellationToken)
    {
        var database = schema is null
            ? await CurrentDatabaseAsync(connection, cancellationToken).ConfigureAwait(false)
            : MySqlIdentifiers.ParseSingleName(schema);

        var rows = database is null
            ? await QueryAsync(
                connection,
                $"SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA NOT IN ({SystemSchemas}) ORDER BY TABLE_SCHEMA, TABLE_NAME",
                [],
                cancellationToken).ConfigureAwait(false)
            : await QueryAsync(
                connection,
                "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema ORDER BY TABLE_NAME",
                [("@schema", database)],
                cancellationToken).ConfigureAwait(false);

        return rows.Select(r => new TableInfo(Text(r[0]), Text(r[1])!, KindOf(Text(r[2])))).ToList();
    }

    public static async Task<TableDescription?> DescribeTableAsync(MySqlConnection connection, string table, CancellationToken cancellationToken)
    {
        var (schema, name) = MySqlIdentifiers.ParseQualifiedName(table);
        schema ??= await CurrentDatabaseAsync(connection, cancellationToken).ConfigureAwait(false);

        var tableRows = schema is null
            ? await QueryAsync(
                connection,
                $"SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_NAME = @table AND TABLE_SCHEMA NOT IN ({SystemSchemas})",
                [("@table", name)],
                cancellationToken).ConfigureAwait(false)
            : await QueryAsync(
                connection,
                "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table",
                [("@schema", schema), ("@table", name)],
                cancellationToken).ConfigureAwait(false);

        // Without a current database the name must identify exactly one table.
        if (tableRows.Count != 1)
        {
            return null;
        }

        schema = Text(tableRows[0][0])!;
        name = Text(tableRows[0][1])!;
        var kind = KindOf(Text(tableRows[0][2]));
        (string, object?)[] key = [("@schema", schema), ("@table", name)];
        var isMariaDb = connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

        var columns = (await QueryAsync(
                connection,
                "SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT FROM information_schema.COLUMNS " +
                "WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION",
                key,
                cancellationToken).ConfigureAwait(false))
            .Select(r => new ColumnDescription(
                Text(r[0])!,
                MySqlIdentifiers.UpperOutsideQuotes(Text(r[1]) ?? string.Empty),
                string.Equals(Text(r[2]), "YES", StringComparison.OrdinalIgnoreCase),
                NormalizeDefault(Text(r[3]), isMariaDb)))
            .ToList();

        var primaryKey = (await QueryAsync(
                connection,
                "SELECT COLUMN_NAME FROM information_schema.KEY_COLUMN_USAGE " +
                "WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table AND CONSTRAINT_NAME = 'PRIMARY' ORDER BY ORDINAL_POSITION",
                key,
                cancellationToken).ConfigureAwait(false))
            .Select(r => Text(r[0])!)
            .ToList();

        var foreignKeyRows = await QueryAsync(
            connection,
            "SELECT CONSTRAINT_NAME, COLUMN_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, REFERENCED_COLUMN_NAME " +
            "FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table " +
            "AND REFERENCED_TABLE_NAME IS NOT NULL ORDER BY CONSTRAINT_NAME, ORDINAL_POSITION",
            key,
            cancellationToken).ConfigureAwait(false);
        var foreignKeys = foreignKeyRows
            .GroupBy(r => Text(r[0])!, StringComparer.Ordinal)
            .Select(g => new ForeignKeyInfo(
                g.Key,
                g.Select(r => Text(r[1])!).ToList(),
                Text(g.First()[2]),
                Text(g.First()[3])!,
                g.Select(r => Text(r[4])!).ToList()))
            .ToList();

        var indexRows = await QueryAsync(
            connection,
            "SELECT INDEX_NAME, NON_UNIQUE, COLUMN_NAME FROM information_schema.STATISTICS " +
            "WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY INDEX_NAME <> 'PRIMARY', INDEX_NAME, SEQ_IN_INDEX",
            key,
            cancellationToken).ConfigureAwait(false);
        var indexes = indexRows
            .GroupBy(r => Text(r[0])!, StringComparer.Ordinal)
            .Select(g => new IndexInfo(
                g.Key,
                g.Select(r => Text(r[2]) ?? "(expression)").ToList(),
                Convert.ToInt64(g.First()[1], CultureInfo.InvariantCulture) == 0))
            .ToList();

        return new TableDescription(schema, name, kind, columns, primaryKey, foreignKeys, indexes);
    }

    /// <summary>
    /// MariaDB 10.2.7+ reports defaults as SQL expressions and a missing default as the text
    /// <c>NULL</c>; MySQL reports the raw value and SQL NULL. Both "no default" forms become null.
    /// </summary>
    internal static string? NormalizeDefault(string? value, bool isMariaDb) =>
        isMariaDb && string.Equals(value, "NULL", StringComparison.OrdinalIgnoreCase) ? null : value;

    internal static TableKind KindOf(string? tableType) =>
        tableType is not null && tableType.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? TableKind.View : TableKind.Table;

    private static async Task<string?> CurrentDatabaseAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(connection, "SELECT DATABASE()", [], cancellationToken).ConfigureAwait(false);
        return Text(rows[0][0]);
    }

    private static async Task<List<object?[]>> QueryAsync(
        MySqlConnection connection,
        string sql,
        (string Name, object? Value)[] parameters,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (parameterName, value) in parameters)
        {
            command.Parameters.AddWithValue(parameterName, value);
        }

        var rows = new List<object?[]>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }
        }

        return rows;
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        string s => s,
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };
}
