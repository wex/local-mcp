using System.Data.Common;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>
/// PostgreSQL through Npgsql (WP 1C). Read-only mode is enforced by the server in two
/// layers: the session starts with <c>default_transaction_read_only = on</c>, and each
/// read-only statement runs in an explicit <c>READ ONLY</c> transaction that the pipeline
/// rolls back. What that does and does not block is in <c>docs/read-only-postgresql.md</c>.
/// </summary>
internal sealed class PostgresDriver : IDatabaseDriver
{
    public DatabaseKind Kind => DatabaseKind.PostgreSql;

    public SqlDialect Dialect => SqlDialect.PostgreSql;

    public Task<DbConnection> OpenAsync(Profile profile, string? secret, AccessMode mode, CancellationToken cancellationToken) =>
        OpenAsync(profile, new ProfileSecrets(secret), mode, cancellationToken);

    /// <summary>Opens with the password and, when set, the client certificate key password (<c>SSL Password</c>).</summary>
    public async Task<DbConnection> OpenAsync(Profile profile, ProfileSecrets secrets, AccessMode mode, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(PostgresConnectionStrings.Build(profile, secrets, mode));
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<DbTransaction> BeginTransactionAsync(DbConnection connection, AccessMode mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var npgsql = connection as NpgsqlConnection
            ?? throw new ArgumentException("The connection was not opened by the PostgreSQL driver.", nameof(connection));

        var transaction = await npgsql.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (mode == AccessMode.ReadOnly)
        {
            try
            {
                // Npgsql sends BEGIN together with this command. SET TRANSACTION must come
                // before the first query of the transaction, which it does.
                await using var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", npgsql, transaction);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        return transaction;
    }

    /// <summary>
    /// Adds positional parameters, which Npgsql sends for <c>$1</c>..<c>$n</c>. Strings are
    /// sent with the type <c>unknown</c>, so the server gives them the type the context
    /// needs, as it does for a quoted literal: <c>created_at &gt; $1</c> with
    /// <c>"2024-01-01"</c> compares timestamps, <c>id = $1</c> with <c>"42"</c> compares
    /// integers. Numbers keep their type (long as int8, double as float8, decimal as
    /// numeric), booleans are boolean, and null is sent without a type.
    /// </summary>
    /// <remarks>
    /// Where nothing gives the server a type for a string or null parameter (<c>SELECT $1</c>,
    /// <c>$1 IS NULL</c>) it fails with "could not determine data type of parameter"; the
    /// statement then needs a cast such as <c>?::text</c>. Sending strings as text instead
    /// would break the more common case, comparing a column with a date, time or number
    /// written as a string.
    /// </remarks>
    public void BindParameters(DbCommand command, IReadOnlyList<object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(parameters);

        foreach (var value in parameters)
        {
            command.Parameters.Add(CreateParameter(value));
        }
    }

    internal static NpgsqlParameter CreateParameter(object? value) => value switch
    {
        null or DBNull => new NpgsqlParameter { Value = DBNull.Value },
        string s => new NpgsqlParameter { Value = s, NpgsqlDbType = NpgsqlDbType.Unknown },
        long l => new NpgsqlParameter { Value = l, NpgsqlDbType = NpgsqlDbType.Bigint },
        double d => new NpgsqlParameter { Value = d, NpgsqlDbType = NpgsqlDbType.Double },
        decimal m => new NpgsqlParameter { Value = m, NpgsqlDbType = NpgsqlDbType.Numeric },
        bool b => new NpgsqlParameter { Value = b, NpgsqlDbType = NpgsqlDbType.Boolean },

        // Outside the contract; let Npgsql infer the type rather than fail.
        _ => new NpgsqlParameter { Value = value },
    };

    public string GetColumnTypeName(DbDataReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader is NpgsqlDataReader npgsql)
        {
            try
            {
                return PostgresValueReader.ColumnTypeName(npgsql.GetPostgresType(ordinal));
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or InvalidCastException)
            {
                // Fall through to the display name.
            }
        }

        return reader.GetDataTypeName(ordinal).ToUpperInvariant();
    }

    /// <summary>
    /// Handles json/jsonb (embedded JSON), arrays (JSON arrays, nested for more dimensions),
    /// numeric (exact text), date and time types (RFC 3339 / ISO 8601 text, including
    /// <c>infinity</c>), interval (ISO 8601 duration), bit strings, uuid, network addresses,
    /// hstore (object), records (array) and the remaining Npgsql-specific types (text).
    /// Text, integers, floats, booleans, money and bytea return false for the pipeline.
    /// </summary>
    public bool TryReadValue(DbDataReader reader, int ordinal, out JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader is NpgsqlDataReader npgsql)
        {
            return PostgresValueReader.TryRead(npgsql, ordinal, out value);
        }

        value = null;
        return false;
    }

    public Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection connection, string? schema, CancellationToken cancellationToken) =>
        PostgresIntrospection.ListTablesAsync(connection, schema, cancellationToken);

    public Task<TableDescription?> DescribeTableAsync(DbConnection connection, string table, CancellationToken cancellationToken) =>
        PostgresIntrospection.DescribeTableAsync(connection, table, cancellationToken);

    public LocalMcpException? TranslateException(Exception exception) => PostgresErrors.Translate(exception);
}
