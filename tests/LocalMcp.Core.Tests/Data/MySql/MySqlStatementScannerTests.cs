using LocalMcp.Core.Data.MySql;

namespace LocalMcp.Core.Tests.Data.MySql;

public sealed class MySqlStatementScannerTests
{
    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT @p1, @p2")]
    [InlineData("SELECT @@SESSION.sql_mode")]
    [InlineData("SELECT '?'")]
    [InlineData("SELECT \"?\"")]
    [InlineData("SELECT `?` FROM t")]
    [InlineData("SELECT 'it''s ?'")]
    [InlineData("SELECT 'a\\'?'")]
    [InlineData("SELECT 1 -- ?\n")]
    [InlineData("SELECT 1 # ?")]
    [InlineData("SELECT 1 /* ? */")]
    [InlineData("SELECT ?name")]
    [InlineData("SELECT @`a?b`")]
    [InlineData("SELECT @'a?b'")]
    [InlineData("SELECT ';', \";\", `;` -- ;\n # ;\n /* ; */")]
    [InlineData("SELECT 1;")]
    [InlineData("SELECT 1 ;  -- done\n /* end */ ")]
    [InlineData("SELECT /*+ MAX_EXECUTION_TIME(1000) */ 1")]
    [InlineData("SELECT '/*!'")]
    public void Clean_statements_pass(string sql) =>
        Assert.Equal(StatementScan.Clean, MySqlStatementScanner.Scan(sql));

    [Theory]
    [InlineData("SELECT ?", 7)]
    [InlineData("SELECT @p1, ?", 12)]
    [InlineData("SELECT 1 WHERE a = ? ", 19)]
    [InlineData("SELECT '?' , ?", 13)]
    [InlineData("SELECT 1--?\n", 10)]
    [InlineData("SELECT ?;", 7)]
    [InlineData("SELECT ??", 7)]
    public void A_bare_question_mark_is_found(string sql, int index) =>
        Assert.Equal(new StatementScan(StatementProblem.PositionalPlaceholder, index), MySqlStatementScanner.Scan(sql));

    [Theory]
    [InlineData("SELECT 1; SELECT 2", 8)]
    [InlineData("SELECT 1;;", 8)]
    [InlineData("SELECT 1; /* c */ DROP TABLE t", 8)]
    [InlineData("SELECT 'a\\'; DROP TABLE t; SELECT '", -1)]
    [InlineData("SELECT 'a'; DROP TABLE t", 10)]
    [InlineData("SELECT 1; /*! DROP TABLE t */", 8)]
    public void A_second_statement_is_found(string sql, int index)
    {
        var scan = MySqlStatementScanner.Scan(sql);
        if (index < 0)
        {
            // With backslash escapes the whole tail is one string literal.
            Assert.Equal(StatementScan.Clean, scan);
        }
        else
        {
            Assert.Equal(new StatementScan(StatementProblem.StatementSeparator, index), scan);
        }
    }

    [Theory]
    [InlineData("SELECT 1 /*!; SET SESSION TRANSACTION READ WRITE; DROP TABLE t; SELECT /* */ 1", 9)]
    [InlineData("SELECT 1 /*!50000 STRAIGHT_JOIN */", 9)]
    [InlineData("SELECT 1 /*M!100000 ; DROP TABLE t */", 9)]
    public void Executable_comments_are_found(string sql, int index) =>
        Assert.Equal(new StatementScan(StatementProblem.ExecutableComment, index), MySqlStatementScanner.Scan(sql));

    [Fact]
    public void Unterminated_constructs_do_not_throw()
    {
        Assert.Equal(StatementScan.Clean, MySqlStatementScanner.Scan("SELECT 'abc"));
        Assert.Equal(StatementScan.Clean, MySqlStatementScanner.Scan("SELECT /* abc"));
        Assert.Equal(StatementScan.Clean, MySqlStatementScanner.Scan("SELECT 'abc\\"));
    }
}
