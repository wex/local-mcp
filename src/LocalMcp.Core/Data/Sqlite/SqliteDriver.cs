using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using Microsoft.Data.Sqlite;

namespace LocalMcp.Core.Data.Sqlite;

/// <summary>
/// SQLite through Microsoft.Data.Sqlite (WP 1B). The profile's connection string names an
/// absolute file path (or <c>:memory:</c>) or, in a portable copy, a path in the project's
/// files folder (<see cref="SqliteDatabasePath"/>); no secret is used.
/// </summary>
internal sealed class SqliteDriver : IDatabaseDriver
{
    // Primary result codes, https://sqlite.org/rescode.html
    private const int SqlitePerm = 3;
    private const int SqliteReadOnly = 8;
    private const int SqliteCantOpen = 14;
    private const int SqliteAuth = 23;
    private const int SqliteNotADb = 26;

    private const string MainSchema = "main";

    private static readonly string[] LocalTimestampFormats =
    [
        "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd'T'HH:mm",
    ];

    private static readonly string[] UtcTimestampFormats = LocalTimestampFormats.Select(f => f + "'Z'").ToArray();

    private static readonly string[] OffsetTimestampFormats = LocalTimestampFormats.Select(f => f + "zzz").ToArray();

    private readonly AppPaths? _paths;

    /// <param name="paths">This copy's paths. Without them the driver behaves as in an installed copy: only absolute paths.</param>
    public SqliteDriver(AppPaths? paths = null) => _paths = paths;

    public DatabaseKind Kind => DatabaseKind.Sqlite;

    public SqlDialect Dialect => SqlDialect.Sqlite;

    public async Task<DbConnection> OpenAsync(Profile profile, string? secret, AccessMode mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);

        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(profile.ConnectionString);
        }
        catch (ArgumentException)
        {
            throw new LocalMcpException(ErrorCode.ConnectionFailed, $"The connection string of profile '{profile.Name}' is not a valid SQLite connection string.");
        }

        // An absolute or project-relative path also rules out URI file names, whose query string
        // could change the open mode. A project-relative one becomes this copy's full path here.
        builder.DataSource = SqliteDatabasePath.Resolve(_paths, profile.Name, builder.DataSource);

        // ReadWrite, not ReadWriteCreate: a profile never creates a database file.
        builder.Mode = mode == AccessMode.ReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite;

        // Pooled connections would keep the user's file open (and locked on Windows) after a call.
        builder.Pooling = false;

        var connection = new InterruptibleSqliteConnection(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            connection.InterruptOn(cancellationToken);
            if (mode == AccessMode.ReadOnly)
            {
                // Mode=ReadOnly still allows TEMP tables; query_only blocks those as well.
                await ExecuteAsync(connection, "PRAGMA query_only = ON", cancellationToken).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<DbTransaction> BeginTransactionAsync(DbConnection connection, AccessMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sqlite = (SqliteConnection)connection;

        // DEFERRED takes no write lock; IMMEDIATE takes it up front so a write does not fail half way with SQLITE_BUSY.
        return Task.FromResult<DbTransaction>(sqlite.BeginTransaction(deferred: mode == AccessMode.ReadOnly));
    }

    public void BindParameters(DbCommand command, IReadOnlyList<object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(parameters);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = string.Create(CultureInfo.InvariantCulture, $"@p{i + 1}");
            parameter.Value = parameters[i] ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    public string GetColumnTypeName(DbDataReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);
        try
        {
            return reader.GetDataTypeName(ordinal).ToUpperInvariant();
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// SQLite stores only INTEGER, REAL, TEXT and BLOB. Where the declared column type says
    /// more, the value is mapped as that type: BOOLEAN 0/1 as a boolean, DECIMAL/NUMERIC as a
    /// string, DATETIME/TIMESTAMP text in SQLite's formats as RFC 3339, a 16-byte UUID/GUID blob
    /// as a GUID string.
    /// </summary>
    public bool TryReadValue(DbDataReader reader, int ordinal, out JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(reader);
        value = null;
        var declared = GetColumnTypeName(reader, ordinal);
        if (declared.Length == 0)
        {
            return false;
        }

        var raw = reader.GetValue(ordinal);
        if (declared.Contains("BOOL", StringComparison.Ordinal) && raw is long flag and (0 or 1))
        {
            value = JsonValue.Create(flag == 1);
            return true;
        }

        if (declared.Contains("DEC", StringComparison.Ordinal) || declared.Contains("NUMERIC", StringComparison.Ordinal))
        {
            switch (raw)
            {
                case long l:
                    value = JsonValue.Create(l.ToString(CultureInfo.InvariantCulture));
                    return true;
                case double d when double.IsFinite(d):
                    value = JsonValue.Create(d.ToString("R", CultureInfo.InvariantCulture));
                    return true;
            }
        }

        if ((declared.Contains("DATE", StringComparison.Ordinal) || declared.Contains("TIME", StringComparison.Ordinal))
            && raw is string text
            && TryParseTimestamp(text, out var timestamp))
        {
            value = JsonValue.Create(timestamp);
            return true;
        }

        if ((declared.Contains("UUID", StringComparison.Ordinal) || declared.Contains("GUID", StringComparison.Ordinal))
            && raw is byte[] { Length: 16 } bytes)
        {
            value = JsonValue.Create(new Guid(bytes).ToString("D"));
            return true;
        }

        return false;
    }

    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection connection, string? schema, CancellationToken cancellationToken)
    {
        var sqlite = (SqliteConnection)connection;
        var database = await ResolveSchemaAsync(sqlite, schema ?? MainSchema, cancellationToken).ConfigureAwait(false);
        if (database is null)
        {
            return [];
        }

        var rows = await QueryAsync(
            sqlite,
            $"SELECT name, type FROM {Quote(database)}.sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name",
            [],
            cancellationToken).ConfigureAwait(false);

        var reportedSchema = IsMain(database) ? null : database;
        return rows
            .Select(r => new TableInfo(reportedSchema, (string)r[0]!, KindOf((string)r[1]!)))
            .ToList();
    }

    public async Task<TableDescription?> DescribeTableAsync(DbConnection connection, string table, CancellationToken cancellationToken)
    {
        var sqlite = (SqliteConnection)connection;
        if (!SqliteName.TryParse(table, out var schemaPart, out var namePart))
        {
            return null;
        }

        var database = await ResolveSchemaAsync(sqlite, schemaPart ?? MainSchema, cancellationToken).ConfigureAwait(false);
        if (database is null)
        {
            return null;
        }

        var master = await QueryAsync(
            sqlite,
            $"SELECT name, type FROM {Quote(database)}.sqlite_master WHERE type IN ('table', 'view') AND name = @name COLLATE NOCASE",
            [("@name", namePart)],
            cancellationToken).ConfigureAwait(false);
        if (master.Count == 0)
        {
            return null;
        }

        var name = (string)master[0][0]!;
        var kind = KindOf((string)master[0][1]!);
        var columns = await ReadColumnsAsync(sqlite, database, name, cancellationToken).ConfigureAwait(false);
        var primaryKey = columns.Where(c => c.PkOrder > 0).OrderBy(c => c.PkOrder).Select(c => c.Name).ToList();

        var descriptions = columns
            .Select(c => new ColumnDescription(
                c.Name,
                c.Type,
                c.Nullable && !(primaryKey.Count == 1 && c.PkOrder == 1 && c.Type == "INTEGER"),
                c.Default))
            .ToList();

        var foreignKeys = await ReadForeignKeysAsync(sqlite, database, name, cancellationToken).ConfigureAwait(false);
        var indexes = await ReadIndexesAsync(sqlite, database, name, cancellationToken).ConfigureAwait(false);

        return new TableDescription(IsMain(database) ? null : database, name, kind, descriptions, primaryKey, foreignKeys, indexes);
    }

    public LocalMcpException? TranslateException(Exception exception)
    {
        if (exception is not SqliteException sqlite)
        {
            return null;
        }

        return sqlite.SqliteErrorCode switch
        {
            SqliteReadOnly => new LocalMcpException(
                ErrorCode.ReadOnlyViolation,
                "The statement tried to write through a read-only connection. Use db_exec for writes.",
                sqlite),
            SqliteCantOpen or SqliteNotADb or SqlitePerm or SqliteAuth => new LocalMcpException(
                ErrorCode.ConnectionFailed,
                $"Cannot open the SQLite database: {sqlite.Message}",
                sqlite),
            _ => new LocalMcpException(ErrorCode.QueryError, sqlite.Message, sqlite),
        };
    }

    internal static bool TryParseTimestamp(string text, out string rfc3339)
    {
        const DateTimeStyles styles = DateTimeStyles.AllowLeadingWhite | DateTimeStyles.AllowTrailingWhite;
        if (DateTime.TryParseExact(text, LocalTimestampFormats, CultureInfo.InvariantCulture, styles, out var local))
        {
            rfc3339 = ValueMapper.FormatDateTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified));
            return true;
        }

        if (DateTime.TryParseExact(
                text,
                UtcTimestampFormats,
                CultureInfo.InvariantCulture,
                styles | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utc))
        {
            rfc3339 = ValueMapper.FormatDateTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
            return true;
        }

        if (DateTimeOffset.TryParseExact(text, OffsetTimestampFormats, CultureInfo.InvariantCulture, styles, out var withOffset))
        {
            rfc3339 = ValueMapper.FormatDateTimeOffset(withOffset);
            return true;
        }

        rfc3339 = string.Empty;
        return false;
    }

    private static async Task<IReadOnlyList<ColumnRow>> ReadColumnsAsync(SqliteConnection connection, string database, string table, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            connection,
            "SELECT name, type, \"notnull\", dflt_value, pk FROM pragma_table_info(@table, @schema) ORDER BY cid",
            [("@table", table), ("@schema", database)],
            cancellationToken).ConfigureAwait(false);

        return rows
            .Select(r => new ColumnRow(
                (string)r[0]!,
                ((string?)r[1] ?? string.Empty).ToUpperInvariant(),
                (long)r[2]! == 0,
                r[3] as string,
                (long)r[4]!))
            .ToList();
    }

    private static async Task<IReadOnlyList<ForeignKeyInfo>> ReadForeignKeysAsync(SqliteConnection connection, string database, string table, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            connection,
            "SELECT id, seq, \"table\", \"from\", \"to\" FROM pragma_foreign_key_list(@table, @schema) ORDER BY id, seq",
            [("@table", table), ("@schema", database)],
            cancellationToken).ConfigureAwait(false);

        var result = new List<ForeignKeyInfo>();
        foreach (var group in rows.GroupBy(r => (long)r[0]!))
        {
            var referencedTable = (string)group.First()[2]!;
            var columns = group.Select(r => (string)r[3]!).ToList();
            var referenced = group.Select(r => r[4] as string).ToList();
            if (referenced.Any(r => r is null))
            {
                // "REFERENCES parent" without columns means the parent's primary key.
                var parentColumns = await ReadColumnsAsync(connection, database, referencedTable, cancellationToken).ConfigureAwait(false);
                referenced = parentColumns.Where(c => c.PkOrder > 0).OrderBy(c => c.PkOrder).Select(c => (string?)c.Name).ToList();
            }

            result.Add(new ForeignKeyInfo(
                string.Create(CultureInfo.InvariantCulture, $"fk_{table}_{group.Key}"),
                columns,
                IsMain(database) ? null : database,
                referencedTable,
                referenced.Select(r => r ?? string.Empty).ToList()));
        }

        return result;
    }

    private static async Task<IReadOnlyList<IndexInfo>> ReadIndexesAsync(SqliteConnection connection, string database, string table, CancellationToken cancellationToken)
    {
        var indexes = await QueryAsync(
            connection,
            "SELECT name, \"unique\" FROM pragma_index_list(@table, @schema) ORDER BY name",
            [("@table", table), ("@schema", database)],
            cancellationToken).ConfigureAwait(false);

        var result = new List<IndexInfo>(indexes.Count);
        foreach (var index in indexes)
        {
            var name = (string)index[0]!;
            var columns = await QueryAsync(
                connection,
                "SELECT name FROM pragma_index_info(@index, @schema) ORDER BY seqno",
                [("@index", name), ("@schema", database)],
                cancellationToken).ConfigureAwait(false);

            result.Add(new IndexInfo(name, columns.Select(c => c[0] as string ?? "(expression)").ToList(), (long)index[1]! != 0));
        }

        return result;
    }

    /// <summary>The attached database's own name for <paramref name="schema"/>, or null when there is none.</summary>
    private static async Task<string?> ResolveSchemaAsync(SqliteConnection connection, string schema, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            connection,
            "SELECT name FROM pragma_database_list WHERE name = @schema COLLATE NOCASE",
            [("@schema", schema)],
            cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : (string)rows[0][0]!;
    }

    private static async Task<List<object?[]>> QueryAsync(
        SqliteConnection connection,
        string sql,
        IReadOnlyList<(string Name, string Value)> parameters,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
#pragma warning disable CA2100 // Only fixed text and identifiers quoted by Quote() are concatenated; values are parameters.
            command.CommandText = sql;
#pragma warning restore CA2100
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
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
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static bool IsMain(string database) => string.Equals(database, MainSchema, StringComparison.OrdinalIgnoreCase);

    private static TableKind KindOf(string type) => type == "view" ? TableKind.View : TableKind.Table;

    private sealed record ColumnRow(string Name, string Type, bool Nullable, string? Default, long PkOrder);
}
