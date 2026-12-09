using LocalMcp.Core.Contracts;
using LocalMcp.Core.Runtime;
using LocalMcp.Core.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace LocalMcp.Core.Tests.Sql;

public sealed class SqlPreparerTests
{
    private const SqlDialect Pg = SqlDialect.PostgreSql;
    private const SqlDialect My = SqlDialect.MySql;
    private const SqlDialect Lite = SqlDialect.Sqlite;

    private static readonly SqlPreparer Preparer = new();

    [Theory]
    // Placeholder forms.
    [InlineData(Pg, "SELECT * FROM t WHERE a = ? AND b = ?", "SELECT * FROM t WHERE a = $1 AND b = $2", 2)]
    [InlineData(My, "SELECT * FROM t WHERE a = ? AND b = ?", "SELECT * FROM t WHERE a = @p1 AND b = @p2", 2)]
    [InlineData(Lite, "SELECT * FROM t WHERE a = ? AND b = ?", "SELECT * FROM t WHERE a = @p1 AND b = @p2", 2)]
    [InlineData(Pg, "SELECT 1", "SELECT 1", 0)]
    [InlineData(Pg, "SELECT ?,?", "SELECT $1,$2", 2)]
    [InlineData(Lite, "INSERT INTO t VALUES(?)", "INSERT INTO t VALUES(@p1)", 1)]
    // Single-quoted strings with '' escapes, all dialects.
    [InlineData(Pg, "SELECT 'it''s ?; ok', ?", "SELECT 'it''s ?; ok', $1", 1)]
    [InlineData(My, "SELECT 'it''s ?; ok', ?", "SELECT 'it''s ?; ok', @p1", 1)]
    [InlineData(Lite, "SELECT 'it''s ?; ok', ?", "SELECT 'it''s ?; ok', @p1", 1)]
    [InlineData(Pg, "SELECT '', ?", "SELECT '', $1", 1)]
    [InlineData(Lite, "SELECT '''', ?", "SELECT '''', @p1", 1)]
    // Backslash: an escape in MySQL strings, a plain character in PostgreSQL and SQLite strings.
    [InlineData(My, @"SELECT 'a\'?;', ?", @"SELECT 'a\'?;', @p1", 1)]
    [InlineData(My, @"SELECT 'a\\', ?", @"SELECT 'a\\', @p1", 1)]
    [InlineData(Pg, @"SELECT 'a\', ?", @"SELECT 'a\', $1", 1)]
    [InlineData(Lite, @"SELECT 'a\', ?", @"SELECT 'a\', @p1", 1)]
    // PostgreSQL E'' strings, and words that merely end in e.
    [InlineData(Pg, @"SELECT E'a\'?;', ?", @"SELECT E'a\'?;', $1", 1)]
    [InlineData(Pg, @"SELECT e'a\\', ?", @"SELECT e'a\\', $1", 1)]
    [InlineData(Pg, @"SELECT E'a''?', ?", @"SELECT E'a''?', $1", 1)]
    [InlineData(Pg, @"SELECT date'a\', ?", @"SELECT date'a\', $1", 1)]
    // PostgreSQL U& strings and identifiers, bit strings.
    [InlineData(Pg, @"SELECT U&'d\0061t?;', ?", @"SELECT U&'d\0061t?;', $1", 1)]
    [InlineData(Pg, @"SELECT u&'\\', ?", @"SELECT u&'\\', $1", 1)]
    [InlineData(Pg, "SELECT U&\"a?\" FROM t WHERE x = ?", "SELECT U&\"a?\" FROM t WHERE x = $1", 1)]
    [InlineData(Pg, "SELECT B'1?' , ?", "SELECT B'1?' , $1", 1)]
    // Double quotes: identifiers in PostgreSQL and SQLite, strings in MySQL.
    [InlineData(Pg, "SELECT \"a?;\"\"b\" FROM t WHERE x = ?", "SELECT \"a?;\"\"b\" FROM t WHERE x = $1", 1)]
    [InlineData(Lite, "SELECT \"a?;\"\"b\" FROM t WHERE x = ?", "SELECT \"a?;\"\"b\" FROM t WHERE x = @p1", 1)]
    [InlineData(My, "SELECT \"a?;\"\"b\", ?", "SELECT \"a?;\"\"b\", @p1", 1)]
    [InlineData(My, "SELECT \"a\\\"?;\", ?", "SELECT \"a\\\"?;\", @p1", 1)]
    [InlineData(Pg, "SELECT \"a\\\" , ?", "SELECT \"a\\\" , $1", 1)]
    // Backtick identifiers: MySQL and SQLite; a plain character in PostgreSQL.
    [InlineData(My, "SELECT `a?;``b` FROM t WHERE x = ?", "SELECT `a?;``b` FROM t WHERE x = @p1", 1)]
    [InlineData(Lite, "SELECT `a?;``b` FROM t WHERE x = ?", "SELECT `a?;``b` FROM t WHERE x = @p1", 1)]
    [InlineData(Pg, "SELECT `?`", "SELECT `$1`", 1)]
    // Bracket identifiers: SQLite only; array subscripts in PostgreSQL.
    [InlineData(Lite, "SELECT [a?;b] FROM t WHERE x = ?", "SELECT [a?;b] FROM t WHERE x = @p1", 1)]
    [InlineData(Lite, "SELECT [a'b] FROM t WHERE x = ?", "SELECT [a'b] FROM t WHERE x = @p1", 1)]
    [InlineData(Pg, "SELECT arr[?] FROM t", "SELECT arr[$1] FROM t", 1)]
    [InlineData(My, "SELECT [?]", "SELECT [@p1]", 1)]
    // PostgreSQL dollar quoting.
    [InlineData(Pg, "SELECT $$a;?'$$, ?", "SELECT $$a;?'$$, $1", 1)]
    [InlineData(Pg, "SELECT $$$$, ?", "SELECT $$$$, $1", 1)]
    [InlineData(Pg, "SELECT $tag$ $$ ?; $tag$, ?", "SELECT $tag$ $$ ?; $tag$, $1", 1)]
    [InlineData(Pg, "SELECT $a$ $A$ ?; $a$, ?", "SELECT $a$ $A$ ?; $a$, $1", 1)]
    [InlineData(Pg, "SELECT $_t1$ ? $_t1$, ?", "SELECT $_t1$ ? $_t1$, $1", 1)]
    [InlineData(Pg, "DO $body$ BEGIN PERFORM 1; END $body$", "DO $body$ BEGIN PERFORM 1; END $body$", 0)]
    [InlineData(Pg, "SELECT $1, ?", "SELECT $1, $1", 1)]
    [InlineData(Pg, "SELECT a$b$c, ?", "SELECT a$b$c, $1", 1)]
    [InlineData(Pg, "SELECT $ ?", "SELECT $ $1", 1)]
    [InlineData(My, "SELECT $$ ? $$", "SELECT $$ @p1 $$", 1)]
    [InlineData(Lite, "SELECT $a, ?", "SELECT $a, @p1", 1)]
    // Line comments.
    [InlineData(Pg, "SELECT ? -- ; ? 'x\nFROM t", "SELECT $1 -- ; ? 'x\nFROM t", 1)]
    [InlineData(My, "SELECT ? -- ; ? 'x\nFROM t", "SELECT @p1 -- ; ? 'x\nFROM t", 1)]
    [InlineData(Lite, "SELECT ? -- ; ? 'x\nFROM t", "SELECT @p1 -- ; ? 'x\nFROM t", 1)]
    [InlineData(Pg, "SELECT 5--?", "SELECT 5--?", 0)]
    [InlineData(Lite, "SELECT 5--?", "SELECT 5--?", 0)]
    [InlineData(My, "SELECT 5--?", "SELECT 5--@p1", 1)]
    [InlineData(My, "SELECT ? --\t?", "SELECT @p1 --\t?", 1)]
    [InlineData(My, "SELECT ? --", "SELECT @p1 --", 1)]
    [InlineData(My, "SELECT ? # ; ? 'x\nFROM t", "SELECT @p1 # ; ? 'x\nFROM t", 1)]
    [InlineData(Pg, "SELECT 5 # ?", "SELECT 5 # $1", 1)]
    [InlineData(Lite, "SELECT 5 # ?", "SELECT 5 # @p1", 1)]
    // Block comments: nested in PostgreSQL only.
    [InlineData(Pg, "SELECT /* ; ? ' */ ?", "SELECT /* ; ? ' */ $1", 1)]
    [InlineData(My, "SELECT /* ; ? ' */ ?", "SELECT /* ; ? ' */ @p1", 1)]
    [InlineData(Lite, "SELECT /* ; ? ' */ ?", "SELECT /* ; ? ' */ @p1", 1)]
    [InlineData(Pg, "SELECT /* a /* b */ ; ? */ ?", "SELECT /* a /* b */ ; ? */ $1", 1)]
    [InlineData(My, "SELECT /* a /* b */ ?", "SELECT /* a /* b */ @p1", 1)]
    [InlineData(Lite, "SELECT /* a /* b */ ?", "SELECT /* a /* b */ @p1", 1)]
    [InlineData(Pg, "SELECT /**/ ?", "SELECT /**/ $1", 1)]
    [InlineData(Pg, "SELECT 4/2/?", "SELECT 4/2/$1", 1)]
    // ?? is a literal ?, including the PostgreSQL JSONB operators.
    [InlineData(Pg, "SELECT * FROM t WHERE data ?? 'key' AND id = ?", "SELECT * FROM t WHERE data ? 'key' AND id = $1", 1)]
    [InlineData(Pg, "SELECT * FROM t WHERE data ??| array['a','b']", "SELECT * FROM t WHERE data ?| array['a','b']", 0)]
    [InlineData(Pg, "SELECT * FROM t WHERE data ??& array[?, ?]", "SELECT * FROM t WHERE data ?& array[$1, $2]", 2)]
    [InlineData(Pg, "SELECT '??', \"??\", $$??$$ /* ?? */", "SELECT '??', \"??\", $$??$$ /* ?? */", 0)]
    [InlineData(Pg, "SELECT ???", "SELECT ?$1", 1)]
    [InlineData(Pg, "SELECT ????", "SELECT ??", 0)]
    [InlineData(My, "SELECT ??", "SELECT ?", 0)]
    [InlineData(Lite, "SELECT ??, ?", "SELECT ?, @p1", 1)]
    // One trailing ';' followed only by whitespace and comments is removed.
    [InlineData(Pg, "SELECT ?;", "SELECT $1", 1)]
    [InlineData(My, "SELECT ? ;  \n", "SELECT @p1", 1)]
    [InlineData(Pg, "SELECT 1; -- done", "SELECT 1", 0)]
    [InlineData(Lite, "SELECT 1 ; /* a */ \n -- b\n", "SELECT 1", 0)]
    [InlineData(Pg, "SELECT 1; /* a /* b */ c */", "SELECT 1", 0)]
    [InlineData(My, "SELECT 1; # done", "SELECT 1", 0)]
    [InlineData(My, "SELECT 1; --", "SELECT 1", 0)]
    [InlineData(Pg, "SELECT ';' ;", "SELECT ';'", 0)]
    [InlineData(Pg, "SELECT 1 /* keep */;", "SELECT 1 /* keep */", 0)]
    [InlineData(Pg, "  SELECT 1  ", "  SELECT 1", 0)]
    public void Rewrites_placeholders_outside_quotes_and_comments(SqlDialect dialect, string sql, string expected, int count)
    {
        var prepared = Preparer.Prepare(sql, dialect);
        Assert.Equal(expected, prepared.Text);
        Assert.Equal(count, prepared.ParameterCount);
    }

    [Theory]
    [InlineData(Pg, "$10, $11")]
    [InlineData(My, "@p10, @p11")]
    [InlineData(Lite, "@p10, @p11")]
    public void Numbers_placeholders_past_nine(SqlDialect dialect, string tail)
    {
        var sql = "SELECT " + string.Join(", ", Enumerable.Repeat("?", 11));
        var prepared = Preparer.Prepare(sql, dialect);
        Assert.EndsWith(tail, prepared.Text, StringComparison.Ordinal);
        Assert.Equal(11, prepared.ParameterCount);
    }

    [Theory]
    [InlineData(Pg, "")]
    [InlineData(My, "")]
    [InlineData(Lite, "")]
    [InlineData(Pg, "  \r\n\t ")]
    [InlineData(Pg, "-- only a comment")]
    [InlineData(Pg, "/* a /* b */ */")]
    [InlineData(My, "# only a comment\n-- and another")]
    [InlineData(Lite, "/* x */ -- y")]
    [InlineData(Pg, ";")]
    [InlineData(My, "  ;  ")]
    [InlineData(Lite, "-- c\n; -- d")]
    public void Rejects_input_without_a_statement(SqlDialect dialect, string sql) =>
        AssertUsage(dialect, sql, "statement");

    [Theory]
    [InlineData(Pg, "SELECT 1; SELECT 2")]
    [InlineData(My, "SELECT 1; SELECT 2")]
    [InlineData(Lite, "SELECT 1; SELECT 2")]
    [InlineData(Pg, "SELECT 1;;")]
    [InlineData(Pg, "SELECT 1; ?")]
    [InlineData(Pg, "SELECT 1; /* c */ x")]
    [InlineData(Pg, "; SELECT 1")]
    [InlineData(Pg, "SELECT 'a;b'; SELECT 2")]
    [InlineData(Pg, "SELECT $$;$$; SELECT 2")]
    [InlineData(Pg, "SELECT 1 -- c\n; DROP TABLE t")]
    [InlineData(My, "SELECT 1; --x")]
    [InlineData(My, "SELECT `a;b`; SELECT 2")]
    [InlineData(Lite, "SELECT [a;b]; SELECT 2")]
    [InlineData(Lite, "SELECT 1;\n'x'")]
    public void Rejects_more_than_one_statement(SqlDialect dialect, string sql) =>
        AssertUsage(dialect, sql, "statement");

    [Theory]
    [InlineData(Pg, "SELECT 'abc", "string literal")]
    [InlineData(My, "SELECT 'abc", "string literal")]
    [InlineData(Lite, "SELECT 'abc", "string literal")]
    [InlineData(Pg, "SELECT 'it''", "string literal")]
    [InlineData(My, @"SELECT 'abc\'", "string literal")]
    [InlineData(My, @"SELECT 'a\', ?", "string literal")]
    [InlineData(My, "SELECT \"abc", "string literal")]
    [InlineData(My, @"SELECT ""abc\""", "string literal")]
    [InlineData(Pg, @"SELECT E'abc\'", "escape string literal")]
    [InlineData(Pg, "SELECT \"abc", "quoted identifier")]
    [InlineData(Pg, "SELECT \"a\"\"", "quoted identifier")]
    [InlineData(Lite, "SELECT \"abc", "quoted identifier")]
    [InlineData(My, "SELECT `abc", "quoted identifier")]
    [InlineData(Lite, "SELECT `a``", "quoted identifier")]
    [InlineData(Lite, "SELECT [abc", "quoted identifier")]
    [InlineData(Pg, "SELECT $$abc", "dollar-quoted string")]
    [InlineData(Pg, "SELECT $$abc$", "dollar-quoted string")]
    [InlineData(Pg, "SELECT $t$abc$t", "dollar-quoted string")]
    [InlineData(Pg, "SELECT $t$abc$T$", "dollar-quoted string")]
    [InlineData(Pg, "SELECT 1 /* abc", "block comment")]
    [InlineData(My, "SELECT 1 /* abc", "block comment")]
    [InlineData(Lite, "SELECT 1 /* abc *", "block comment")]
    [InlineData(Pg, "SELECT 1 /* a /* b */", "block comment")]
    [InlineData(Pg, "SELECT 1; /* abc", "block comment")]
    [InlineData(Pg, "SELECT 1; '", "statement")]
    public void Rejects_unterminated_constructs(SqlDialect dialect, string sql, string what) =>
        AssertUsage(dialect, sql, what);

    [Theory]
    [InlineData("SELECT 1 /*!; SET SESSION TRANSACTION READ WRITE; DROP TABLE t; SELECT */ 1")]
    [InlineData("SELECT /*!50000 SQL_NO_CACHE */ a FROM t")]
    [InlineData("SELECT /*M!100100 1 */ 2")]
    public void Rejects_mysql_executable_comments(string sql) =>
        AssertUsage(SqlDialect.MySql, sql, "executable comment");

    [Theory]
    [InlineData(SqlDialect.MySql, "SELECT /* ! not executable */ 1", "SELECT /* ! not executable */ 1")]
    [InlineData(SqlDialect.MySql, "SELECT '/*!' AS a", "SELECT '/*!' AS a")]
    [InlineData(SqlDialect.PostgreSql, "SELECT /*! fine in PostgreSQL */ 1", "SELECT /*! fine in PostgreSQL */ 1")]
    [InlineData(SqlDialect.Sqlite, "SELECT /*M! fine in SQLite */ 1", "SELECT /*M! fine in SQLite */ 1")]
    public void Allows_comments_that_only_look_executable(SqlDialect dialect, string sql, string expected) =>
        Assert.Equal(expected, Preparer.Prepare(sql, dialect).Text);

    [Fact]
    public void Error_messages_point_at_the_position()
    {
        var ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare("SELECT 1;\n  SELECT 2", Pg));
        Assert.Contains("line 1, column 9", ex.Message, StringComparison.Ordinal);

        ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare("SELECT 1\nFROM t\nWHERE a = 'x", Pg));
        Assert.Contains("line 3, column 11", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_an_unknown_dialect() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Preparer.Prepare("SELECT 1", (SqlDialect)99));

    [Fact]
    public void Service_module_registers_the_preparer()
    {
        var services = new ServiceCollection().AddServiceModules(typeof(SqlPreparer).Assembly);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<SqlPreparer>(provider.GetRequiredService<ISqlPreparer>());
    }

    private static void AssertUsage(SqlDialect dialect, string sql, string messagePart)
    {
        var ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare(sql, dialect));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
    }
}
