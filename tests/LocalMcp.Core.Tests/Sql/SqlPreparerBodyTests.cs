using LocalMcp.Core.Contracts;
using LocalMcp.Core.Sql;

namespace LocalMcp.Core.Tests.Sql;

/// <summary>Routine and trigger bodies that contain ';' (SPEC 5): accepted as one statement, never as two.</summary>
public sealed class SqlPreparerBodyTests
{
    private static readonly SqlPreparer Preparer = new();

    [Theory]
    [MemberData(nameof(StatementBodyCases.Accepted), MemberType = typeof(StatementBodyCases))]
    public void Accepts_a_body_with_semicolons_as_one_statement(SqlDialect dialect, string sql)
    {
        var prepared = Preparer.Prepare(sql, dialect);

        // Unchanged, except that one trailing ';' (after the body's END) is dropped.
        Assert.Equal(sql.TrimEnd().TrimEnd(';').TrimEnd(), prepared.Text);
        Assert.Equal(0, prepared.ParameterCount);
    }

    [Theory]
    [MemberData(nameof(StatementBodyCases.MultipleStatements), MemberType = typeof(StatementBodyCases))]
    public void Rejects_a_second_statement_before_around_or_after_a_body(SqlDialect dialect, string sql)
    {
        var ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare(sql, dialect));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains("one statement", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(StatementBodyCases.Unbalanced), MemberType = typeof(StatementBodyCases))]
    public void Rejects_an_unbalanced_body(SqlDialect dialect, string sql, string messagePart)
    {
        var ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare(sql, dialect));
        Assert.Equal(ErrorCode.Usage, ex.Code);
        Assert.Contains(messagePart, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SqlDialect.MySql, "CREATE PROCEDURE p(IN a INT) BEGIN SELECT a, ?; SELECT ?; END;", "CREATE PROCEDURE p(IN a INT) BEGIN SELECT a, @p1; SELECT @p2; END", 2)]
    [InlineData(SqlDialect.Sqlite, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT ?; END", "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT @p1; END", 1)]
    [InlineData(SqlDialect.PostgreSql, "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT ?; END", "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT $1; END", 1)]
    public void Rewrites_placeholders_inside_a_body(SqlDialect dialect, string sql, string expected, int count)
    {
        var prepared = Preparer.Prepare(sql, dialect);
        Assert.Equal(expected, prepared.Text);
        Assert.Equal(count, prepared.ParameterCount);
    }

    [Theory]
    [InlineData("CREATE PROCEDURE p() BEGIN SELECT 1 /*!; DROP TABLE x */; END")]
    [InlineData("CREATE PROCEDURE p() BEGIN /*M!100100 SELECT 1; */ END")]
    public void Executable_comments_stay_rejected_inside_a_body(string sql)
    {
        var ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare(sql, SqlDialect.MySql));
        Assert.Contains("executable comment", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Messages_point_at_the_unclosed_block_and_the_end_of_the_body()
    {
        var ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare("CREATE PROCEDURE p()\nBEGIN\n  IF 1 THEN SELECT 1;\nEND", SqlDialect.MySql));
        Assert.Contains("IF at line 3, column 3", ex.Message, StringComparison.Ordinal);
        Assert.Contains("END IF", ex.Message, StringComparison.Ordinal);

        ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare("CREATE TRIGGER tr AFTER INSERT ON t\nBEGIN SELECT 1; END\nDELETE FROM t", SqlDialect.Sqlite));
        Assert.Contains("END at line 2, column 17", ex.Message, StringComparison.Ordinal);

        ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare("CREATE PROCEDURE p() SELECT 1; SELECT 2", SqlDialect.MySql));
        Assert.Contains("BEGIN ... END body", ex.Message, StringComparison.Ordinal);

        ex = Assert.Throws<LocalMcpException>(() => Preparer.Prepare("SELECT 1; SELECT 2", SqlDialect.MySql));
        Assert.DoesNotContain("BEGIN", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SqlDialect.MySql)]
    [InlineData(SqlDialect.Sqlite)]
    [InlineData(SqlDialect.PostgreSql)]
    public void Deep_nesting_is_tracked(SqlDialect dialect)
    {
        var sql = dialect switch
        {
            SqlDialect.MySql => "CREATE PROCEDURE p() BEGIN " + string.Concat(Enumerable.Repeat("BEGIN ", 200)) + "SELECT 1; " + string.Concat(Enumerable.Repeat("END; ", 200)) + "END",
            SqlDialect.Sqlite => "CREATE TRIGGER tr AFTER INSERT ON t BEGIN SELECT " + string.Concat(Enumerable.Repeat("CASE WHEN 1 THEN ", 200)) + "1" + string.Concat(Enumerable.Repeat(" END", 200)) + "; END",
            _ => "CREATE FUNCTION f() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT " + string.Concat(Enumerable.Repeat("CASE WHEN true THEN ", 200)) + "1" + string.Concat(Enumerable.Repeat(" END", 200)) + "; END",
        };

        Assert.Equal(sql, Preparer.Prepare(sql, dialect).Text);
        Assert.Throws<LocalMcpException>(() => Preparer.Prepare(sql + "; SELECT 2", dialect));
    }
}
