using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using LocalMcp.Core.Contracts;
using MySqlConnector;

namespace LocalMcp.Core.Data.MySql;

/// <summary>
/// <see cref="IDatabaseDriver"/> for MySQL 8.x and MariaDB 10.6+ through MySqlConnector (WP 1D).
/// </summary>
/// <remarks>
/// <para>Read-only mode has two layers (see <c>docs/read-only-mysql.md</c>): the session is
/// set to <c>SET SESSION TRANSACTION READ ONLY</c> when the connection is opened, and every
/// statement runs in <c>START TRANSACTION READ ONLY</c>. The transaction alone is not
/// enough: DDL commits the open transaction implicitly before it runs, and after that
/// implicit commit the server falls back to the session's access mode. Only the session
/// setting makes DDL fail.</para>
/// <para>Both modes set the session access mode explicitly and the connection string forces
/// <c>ConnectionReset=true</c>, so a pooled connection never carries the access mode,
/// temporary tables, user variables or <c>GET_LOCK</c> locks from one call into the next.</para>
/// <para>The session setting only holds if a call cannot run a second statement that turns
/// it off (<c>SET SESSION TRANSACTION READ WRITE</c>). MySqlConnector always enables
/// multi-statements, and the server runs <c>/*! ... */</c> comment content as SQL, so
/// <see cref="BindParameters"/> rejects executable comments and a <c>;</c> followed by more
/// SQL (<see cref="MySqlStatementScanner"/>).</para>
/// </remarks>
public sealed class MySqlDriver : IDatabaseDriver
{
    private const string ReadOnlySessionSql = "SET SESSION TRANSACTION READ ONLY";
    private const string ReadWriteSessionSql = "SET SESSION TRANSACTION READ WRITE";

    // Without NO_BACKSLASH_ESCAPES and ANSI_QUOTES the server reads '...' and "..." the way
    // the lexer and the statement scanner do: with ANSI_QUOTES, "a\"; DROP TABLE t; -- " would
    // be one string to them but two statements to the server.
    private const string BackslashEscapesSql =
        "SET SESSION sql_mode = TRIM(BOTH ',' FROM REPLACE(REPLACE(CONCAT(',', @@SESSION.sql_mode, ','), ',NO_BACKSLASH_ESCAPES,', ','), ',ANSI_QUOTES,', ','))";

    public DatabaseKind Kind => DatabaseKind.MySql;

    public SqlDialect Dialect => SqlDialect.MySql;

    public Task<DbConnection> OpenAsync(Profile profile, string? secret, AccessMode mode, CancellationToken cancellationToken) =>
        OpenAsync(profile, new ProfileSecrets(secret), mode, cancellationToken);

    /// <summary>Opens with the password and, when set, the client certificate key password (<c>CertificatePassword</c>).</summary>
    public async Task<DbConnection> OpenAsync(Profile profile, ProfileSecrets secrets, AccessMode mode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var connection = new MySqlConnection(BuildConnectionString(profile.ConnectionString, secrets));
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = SessionSetupSql(mode);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
        var mySql = AsMySqlConnection(connection);

        // MySqlConnector sends "start transaction read only" / "start transaction read write".
        return await mySql.BeginTransactionAsync(IsolationLevel.RepeatableRead, mode == AccessMode.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
    }

    public void BindParameters(DbCommand command, IReadOnlyList<object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(parameters);

        // The statement is checked here because this is the last point before it is sent.
        if (string.IsNullOrEmpty(command.CommandText))
        {
            throw new InvalidOperationException("Set the command text before binding parameters; the MySQL driver checks the statement here.");
        }

        CheckStatement(command.CommandText);

        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = ParameterName(i);
            parameter.Value = ToParameterValue(parameters[i], i);
            command.Parameters.Add(parameter);
        }
    }

    public string GetColumnTypeName(DbDataReader reader, int ordinal)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return MySqlValues.ColumnTypeName(reader.GetDataTypeName(ordinal), reader.GetFieldType(ordinal));
    }

    public bool TryReadValue(DbDataReader reader, int ordinal, out JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return MySqlValues.TryRead(reader, ordinal, out value);
    }

    public Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection connection, string? schema, CancellationToken cancellationToken) =>
        MySqlIntrospection.ListTablesAsync(AsMySqlConnection(connection), schema, cancellationToken);

    public Task<TableDescription?> DescribeTableAsync(DbConnection connection, string table, CancellationToken cancellationToken) =>
        MySqlIntrospection.DescribeTableAsync(AsMySqlConnection(connection), table, cancellationToken);

    public LocalMcpException? TranslateException(Exception exception) => MySqlErrors.Translate(exception);

    /// <summary>The name <see cref="ISqlPreparer"/> gives the placeholder at <paramref name="index"/> (0-based).</summary>
    internal static string ParameterName(int index) => "@p" + (index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Session setup run right after opening: the access mode (see the class remarks), and
    /// sql_mode without NO_BACKSLASH_ESCAPES and ANSI_QUOTES so that the server reads string literals the way
    /// the SQL lexer, MySqlConnector's parameter escaping and <see cref="MySqlStatementScanner"/> do.
    /// </summary>
    internal static string SessionSetupSql(AccessMode mode) =>
        (mode == AccessMode.ReadOnly ? ReadOnlySessionSql : ReadWriteSessionSql) + ";" + BackslashEscapesSql;

    /// <summary>
    /// Rejects what the server would run differently from what the SQL lexer saw: a second
    /// statement (also one hidden in a <c>/*! */</c> comment) or a bare <c>?</c>.
    /// </summary>
    internal static void CheckStatement(string sql)
    {
        var scan = MySqlStatementScanner.Scan(sql);
        var message = scan.Problem switch
        {
            StatementProblem.None => null,
            StatementProblem.PositionalPlaceholder =>
                "The statement contains a literal ? outside quotes (written ?? in the request). MySQL has no such syntax, " +
                "and the MySQL client library would treat it as a parameter. Put the ? inside a string literal instead.",
            StatementProblem.StatementSeparator =>
                "Only one statement per call is allowed.",
            StatementProblem.ExecutableComment =>
                "Executable comments (/*! ... */, /*M! ... */) are not allowed: the server runs their content as SQL. " +
                "Write the SQL without the comment markers.",
            _ => throw new InvalidOperationException(scan.Problem.ToString()),
        };

        if (message is not null)
        {
            throw new LocalMcpException(ErrorCode.Usage, message);
        }
    }

    /// <summary>
    /// The profile's connection string with the password from the secret store and the
    /// options this driver relies on forced, whatever the profile says.
    /// </summary>
    internal static string BuildConnectionString(string profileConnectionString, string? secret) =>
        BuildConnectionString(profileConnectionString, new ProfileSecrets(secret));

    /// <summary>
    /// Like <see cref="BuildConnectionString(string, string?)"/>, and sets
    /// <c>CertificatePassword</c> (the password of the client certificate file or key) when
    /// <see cref="ProfileSecrets.ClientKeyPassword"/> is set. The result contains both secrets.
    /// </summary>
    internal static string BuildConnectionString(string profileConnectionString, ProfileSecrets secrets)
    {
        secrets ??= ProfileSecrets.None;
        MySqlConnectionStringBuilder builder;
        try
        {
            builder = new MySqlConnectionStringBuilder(profileConnectionString ?? string.Empty);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            // The original message can quote the offending value; do not pass it on.
            throw new LocalMcpException(
                ErrorCode.ConnectionFailed,
                "The profile's connection string is not a valid MySqlConnector connection string.");
        }

        if (secrets.Password is not null)
        {
            builder.Password = secrets.Password;
        }

        if (secrets.ClientKeyPassword is not null)
        {
            builder.CertificatePassword = secrets.ClientKeyPassword;
        }

        // Never let the connection string (and so the password) be read back from an open connection.
        builder.PersistSecurityInfo = false;

        // Reset session state (temporary tables, user variables, GET_LOCK locks, access mode)
        // whenever a pooled connection is reused, so nothing leaks between calls or modes.
        builder.ConnectionReset = true;

        // LOAD DATA LOCAL INFILE lets the server read any file the app can read. Never allow it.
        builder.AllowLoadLocalInfile = false;

        // Introspection runs on a connection that may already have a transaction open.
        builder.IgnoreCommandTransaction = true;

        // Statements may use @variables of their own; placeholders are always @p1..@pn and
        // the pipeline binds every one of them.
        builder.AllowUserVariables = true;

        // Zero dates (0000-00-00) must be readable; values come back as MySqlDateTime and
        // MySqlValues formats them.
        builder.AllowZeroDateTime = true;
        builder.ConvertZeroDateTime = false;

        // CHAR(36) and BINARY(16) stay strings and bytes instead of becoming System.Guid.
        builder.GuidFormat = MySqlGuidFormat.None;

        // The session runs with backslash escapes (SessionSetupSql), so parameter values must
        // be escaped for that mode too.
        builder.NoBackslashEscapes = false;

        return builder.ConnectionString;
    }

    private static object ToParameterValue(object? value, int index) => value switch
    {
        null => DBNull.Value,
        string or long or double or decimal or bool => value,
        int i => (long)i,
        _ => throw new LocalMcpException(
            ErrorCode.Usage,
            $"Parameter {index + 1} has an unsupported type ({value.GetType().Name}); use null, a string, a number or a boolean."),
    };

    private static MySqlConnection AsMySqlConnection(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection as MySqlConnection
            ?? throw new ArgumentException("The connection was not opened by the MySQL driver.", nameof(connection));
    }
}
