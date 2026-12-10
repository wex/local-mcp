using System.Data.Common;
using System.Text.Json.Nodes;

namespace LocalMcp.Core.Contracts;

/// <summary>SQL dialects the lexer knows (SPEC 5).</summary>
public enum SqlDialect
{
    /// <summary>Dollar quoting, E'' strings, nested block comments. Placeholders become <c>$1</c>, <c>$2</c>, ...</summary>
    PostgreSql,

    /// <summary>Backtick identifiers, backslash escapes, <c>#</c> comments. Placeholders become <c>@p1</c>, <c>@p2</c>, ...</summary>
    MySql,

    /// <summary>Placeholders become <c>@p1</c>, <c>@p2</c>, ...</summary>
    Sqlite,
}

public static class SqlDialects
{
    /// <summary>The dialect the lexer uses for a database kind.</summary>
    public static SqlDialect ForKind(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => SqlDialect.PostgreSql,
        DatabaseKind.MySql => SqlDialect.MySql,
        DatabaseKind.Sqlite => SqlDialect.Sqlite,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

/// <summary>Whether a connection and transaction may change data.</summary>
public enum AccessMode
{
    ReadOnly,
    ReadWrite,
}

/// <summary>The secrets a connection may need. Never logged, never in a message.</summary>
public sealed record ProfileSecrets(string? Password, string? ClientKeyPassword = null)
{
    public static ProfileSecrets None { get; } = new(Password: null);

    public override string ToString() => "ProfileSecrets { (hidden) }";
}

/// <summary>SQL ready to send: placeholders rewritten for the dialect.</summary>
public sealed record PreparedSql(string Text, int ParameterCount);

/// <summary>
/// SQL lexer front end (WP 1A). Exists for correctness, not security (SPEC 5).
/// </summary>
public interface ISqlPreparer
{
    /// <summary>
    /// Validates and rewrites one statement.
    /// <list type="bullet">
    /// <item>Empty input, or more than one statement, throws <see cref="LocalMcpException"/>
    /// with <see cref="ErrorCode.Usage"/>. One trailing <c>;</c> followed only by whitespace
    /// and comments is allowed and removed. A <c>;</c> inside the body of a routine or trigger
    /// (SQLite <c>CREATE TRIGGER ... BEGIN ... END</c>, PostgreSQL <c>CREATE FUNCTION|PROCEDURE
    /// ... BEGIN ATOMIC ... END</c>, MySQL/MariaDB <c>CREATE PROCEDURE|FUNCTION|TRIGGER|EVENT</c>
    /// with a <c>BEGIN ... END</c> body) does not end the statement; an unclosed body, or SQL
    /// after its final <c>END</c>, throws <see cref="ErrorCode.Usage"/>.</item>
    /// <item>Each <c>?</c> outside literals, quoted identifiers and comments becomes the
    /// dialect's n-th placeholder (see <see cref="SqlDialect"/>); <c>??</c> becomes a literal
    /// <c>?</c>.</item>
    /// <item>In <see cref="SqlDialect.MySql"/>, executable comments (<c>/*! ... */</c>,
    /// <c>/*M! ... */</c>) throw <see cref="ErrorCode.Usage"/>: the server runs their content,
    /// so the statement would not be what the lexer (and an approval prompt) shows.</item>
    /// </list>
    /// Also called before an approval prompt, so the user is never asked about a statement
    /// that would be rejected anyway.
    /// </summary>
    PreparedSql Prepare(string sql, SqlDialect dialect);
}

/// <summary>
/// One database engine (WP 1B for SQLite, 1C PostgreSQL, 1D MySQL/MariaDB). The query
/// pipeline (<see cref="IQueryRunner"/>) owns limits, timeouts, transactions' lifetime and
/// the generic type mapping; a driver supplies only what differs per engine.
/// </summary>
/// <remarks>
/// Every method that can fail with a driver exception may let it escape; the pipeline
/// calls <see cref="TranslateException"/>. Messages produced there must not contain the
/// password or the full connection string.
/// </remarks>
public interface IDatabaseDriver
{
    DatabaseKind Kind { get; }

    SqlDialect Dialect { get; }

    /// <summary>
    /// Opens a connection for the profile. In <see cref="AccessMode.ReadOnly"/> the
    /// connection itself is made read-only where the engine supports it (SPEC 7.2):
    /// PostgreSQL sets <c>default_transaction_read_only = on</c>, MySQL/MariaDB run
    /// <c>SET SESSION TRANSACTION READ ONLY</c> (DDL commits implicitly and would otherwise
    /// escape a read-only transaction), SQLite opens with <c>Mode=ReadOnly</c> and
    /// <c>PRAGMA query_only</c>.
    /// </summary>
    Task<DbConnection> OpenAsync(Profile profile, string? secret, AccessMode mode, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="OpenAsync(Profile, string?, AccessMode, CancellationToken)"/> with every
    /// secret; the pipeline calls this one. Drivers that support an encrypted client
    /// certificate key override it to apply <see cref="ProfileSecrets.ClientKeyPassword"/>.
    /// </summary>
    Task<DbConnection> OpenAsync(Profile profile, ProfileSecrets secrets, AccessMode mode, CancellationToken cancellationToken) =>
        OpenAsync(profile, (secrets ?? ProfileSecrets.None).Password, mode, cancellationToken);

    /// <summary>
    /// Begins the transaction a statement runs in. In <see cref="AccessMode.ReadOnly"/>
    /// this is a <c>READ ONLY</c> transaction (PostgreSQL, MySQL/MariaDB). The pipeline
    /// always rolls back read-only transactions.
    /// </summary>
    Task<DbTransaction> BeginTransactionAsync(DbConnection connection, AccessMode mode, CancellationToken cancellationToken);

    /// <summary>
    /// Adds <paramref name="parameters"/> to the command in order, named to match what
    /// <see cref="ISqlPreparer"/> produced for <see cref="Dialect"/>. Values are null,
    /// <see cref="string"/>, <see cref="long"/>, <see cref="double"/>, <see cref="decimal"/>
    /// or <see cref="bool"/>.
    /// <para>The pipeline calls this for <b>every</b> statement, also with zero parameters,
    /// after <see cref="DbCommand.CommandText"/> is set; a driver may use it as the last check
    /// of the statement (the MySQL driver rejects statements the server would split).</para>
    /// </summary>
    void BindParameters(DbCommand command, IReadOnlyList<object?> parameters);

    /// <summary>The engine's type name for a result column, upper case (e.g. INT8, VARCHAR).</summary>
    string GetColumnTypeName(DbDataReader reader, int ordinal);

    /// <summary>
    /// Hook for engine-specific values (JSONB, arrays, intervals, ...). Return false to let
    /// the pipeline map the CLR value with the SPEC 6 rules. Not called for DBNull.
    /// May read the column more than once, and the pipeline reads it again when this returns
    /// false, so readers must not use <see cref="System.Data.CommandBehavior.SequentialAccess"/>.
    /// </summary>
    bool TryReadValue(DbDataReader reader, int ordinal, out JsonNode? value);

    Task<IReadOnlyList<TableInfo>> ListTablesAsync(DbConnection connection, string? schema, CancellationToken cancellationToken);

    /// <summary>
    /// <paramref name="table"/> is <c>name</c> or <c>schema.name</c>, each part optionally
    /// quoted in the dialect's syntax. Returns null when the table does not exist.
    /// </summary>
    Task<TableDescription?> DescribeTableAsync(DbConnection connection, string table, CancellationToken cancellationToken);

    /// <summary>
    /// Maps a driver exception to <see cref="ErrorCode.ConnectionFailed"/>,
    /// <see cref="ErrorCode.QueryError"/>, <see cref="ErrorCode.ReadOnlyViolation"/> or
    /// <see cref="ErrorCode.Timeout"/> with a redacted message. Returns null for
    /// exceptions the driver does not recognise.
    /// </summary>
    LocalMcpException? TranslateException(Exception exception);
}

/// <summary>A statement for a profile, as a tool call or script provides it.</summary>
/// <param name="Profile">Profile name, case-insensitive.</param>
/// <param name="Sql">One statement with <c>?</c> placeholders.</param>
/// <param name="Parameters">Values bound in order; see <see cref="IDatabaseDriver.BindParameters"/> for allowed types.</param>
/// <param name="Limits">Lowers the profile's ceilings for this call; never raises them.</param>
public sealed record StatementRequest(
    string Profile,
    string Sql,
    IReadOnlyList<object?> Parameters,
    RequestedLimits? Limits = null);

/// <summary>A read-only statement whose rows are streamed to a consumer (see <see cref="IQueryRunner.StreamAsync"/>).</summary>
/// <param name="Timeout">Lowers the profile's <see cref="LoadLimits.Timeout"/>; never raises it.</param>
public sealed record StreamRequest(
    string Profile,
    string Sql,
    IReadOnlyList<object?> Parameters,
    TimeSpan? Timeout = null);

/// <summary>What a stream consumer gets: the resolved profile, its driver and the open reader.</summary>
public sealed record StreamContext(Profile Profile, IDatabaseDriver Driver, System.Data.Common.DbDataReader Reader);

/// <summary>
/// The query pipeline (WP 1B): resolves the profile and secret, picks the driver, prepares
/// SQL, enforces read-only mode and limits, maps types.
/// </summary>
/// <remarks>
/// Every method throws <see cref="LocalMcpException"/> with
/// <see cref="ErrorCode.UnknownProfile"/> for a missing profile or one with
/// <see cref="Profile.EnabledForAgents"/> false. Cancellation of the token cancels the
/// running command and surfaces as <see cref="OperationCanceledException"/>; hitting the
/// timeout surfaces as <see cref="ErrorCode.Timeout"/>.
/// </remarks>
public interface IQueryRunner
{
    /// <summary>Runs one statement read-only (SPEC 7.2). The transaction is always rolled back.</summary>
    Task<QueryResult> QueryAsync(StatementRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one writing statement and commits. Throws <see cref="ErrorCode.WriteNotAllowed"/>
    /// when the profile's write mode is <see cref="WriteMode.Never"/>. Does <b>not</b> ask for
    /// approval: for <see cref="WriteMode.Ask"/> the caller must have obtained it first.
    /// </summary>
    Task<ExecResult> ExecAsync(StatementRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<TableInfo>> ListTablesAsync(string profile, string? schema, CancellationToken cancellationToken);

    /// <summary>Throws <see cref="ErrorCode.Usage"/> when the table does not exist.</summary>
    Task<TableDescription> DescribeAsync(string profile, string table, CancellationToken cancellationToken);

    /// <summary>Applies <see cref="QueryLimits.MaxBytes"/> by leaving out whole tables (SPEC 5).</summary>
    Task<SchemaResult> SchemaAsync(string profile, string? schema, RequestedLimits? limits, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one statement read-only like <see cref="QueryAsync"/> (same profile, preparation,
    /// pause and error rules, always rolled back) but hands the open reader to
    /// <paramref name="consume"/> instead of collecting rows; the workspace loader uses it.
    /// The timeout is the profile's <see cref="Profile.LoadCeiling"/> timeout, lowered by the
    /// request; row and byte limits are the consumer's job.
    /// </summary>
    Task<T> StreamAsync<T>(StreamRequest request, Func<StreamContext, CancellationToken, Task<T>> consume, CancellationToken cancellationToken);

    /// <summary>
    /// Used by the app's "Test connection" button: connects with a profile that may not be
    /// saved yet. Ignores <see cref="Profile.EnabledForAgents"/>.
    /// </summary>
    Task TestConnectionAsync(Profile profile, string? secret, CancellationToken cancellationToken);

    /// <summary>Like the other overload, with every secret (the profiles page passes the client key password too).</summary>
    Task TestConnectionAsync(Profile profile, ProfileSecrets secrets, CancellationToken cancellationToken) =>
        TestConnectionAsync(profile, (secrets ?? ProfileSecrets.None).Password, cancellationToken);
}
