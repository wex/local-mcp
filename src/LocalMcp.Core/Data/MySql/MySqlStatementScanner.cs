using System.Globalization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Sql;

namespace LocalMcp.Core.Data.MySql;

/// <summary>What <see cref="MySqlStatementScanner"/> found wrong with a statement.</summary>
internal enum StatementProblem
{
    None,

    /// <summary>A bare <c>?</c>: MySqlConnector would bind it to the parameter at the same ordinal.</summary>
    PositionalPlaceholder,

    /// <summary>
    /// A <c>;</c> followed by more SQL outside a routine body, SQL after the END that closes a
    /// body, or a body that is not closed: the server might run a second statement.
    /// </summary>
    StatementSeparator,

    /// <summary><c>/*! ... */</c> or <c>/*M! ... */</c>: the server runs the content as SQL.</summary>
    ExecutableComment,
}

internal readonly record struct StatementScan(StatementProblem Problem, int Index)
{
    public static StatementScan Clean { get; } = new(StatementProblem.None, -1);
}

/// <summary>
/// Reads a statement the way MySqlConnector and the server split it, as a second line of
/// defence behind the SQL lexer (which is not a security boundary, SPEC 5).
/// </summary>
/// <remarks>
/// <para>MySqlConnector always enables CLIENT_MULTI_STATEMENTS, so the server runs every
/// statement in the text it receives. MySQL and MariaDB also run the content of
/// <c>/*! ... */</c> (and MariaDB's <c>/*M! ... */</c>) comments as code, so a <c>;</c>
/// inside one ends the statement on the server while a lexer sees a comment. A second
/// statement in the same call could switch the session to READ WRITE and run DDL, so the
/// driver rejects both forms.</para>
/// <para>Rules mirror MySqlConnector 2.x <c>SqlParser</c> and the server with backslash
/// escapes on (the driver turns NO_BACKSLASH_ESCAPES off): '…', "…" and `…` quoting,
/// <c>--</c> followed by whitespace or a control character, <c>#</c> and <c>/* */</c>
/// comments; <c>?</c> or <c>@</c> followed by a name character is a named parameter or
/// variable.</para>
/// <para>A <c>;</c> inside the body of <c>CREATE PROCEDURE|FUNCTION|TRIGGER|EVENT ... BEGIN
/// ... END</c> does not end the statement: the server parses the whole compound statement as
/// one (MySqlConnector sends the text as one COM_QUERY; <c>DELIMITER</c> exists only in the
/// mysql command-line client). Bodies follow <see cref="StatementBodyTracker"/>, the rule the
/// SQL lexer uses, so the two agree.</para>
/// </remarks>
internal static class MySqlStatementScanner
{
    /// <summary>The first problem in <paramref name="sql"/>, or <see cref="StatementScan.Clean"/>.</summary>
    public static StatementScan Scan(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        // The same body rule as the SQL lexer: a ';' inside CREATE PROCEDURE ... BEGIN ... END
        // and the other routine forms is part of the statement.
        var body = new StatementBodyTracker(sql, SqlDialect.MySql, Position);
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var start = i;
            switch (c)
            {
                case '\'' or '"' or '`':
                    i = SkipQuoted(sql, i, c);
                    body.Quoted(start, i);
                    break;

                case '#':
                    i = SkipLine(sql, i);
                    break;

                case '-' when IsDashComment(sql, i):
                    i = SkipLine(sql, i);
                    break;

                case '/' when i + 1 < sql.Length && sql[i + 1] == '*':
                    if (IsExecutableComment(sql, i))
                    {
                        return new StatementScan(StatementProblem.ExecutableComment, i);
                    }

                    i = SkipBlockComment(sql, i);
                    break;

                case ';':
                    if (body.Semicolon(i))
                    {
                        i++;
                        break;
                    }

                    if (body.Finish() is { } bodyProblem)
                    {
                        return new StatementScan(StatementProblem.StatementSeparator, bodyProblem.Index);
                    }

                    if (!OnlyCommentsFollow(sql, i + 1))
                    {
                        return new StatementScan(StatementProblem.StatementSeparator, i);
                    }

                    return StatementScan.Clean;

                case '?':
                    if (i + 1 < sql.Length && IsNameChar(sql[i + 1]))
                    {
                        i = SkipName(sql, i + 1);
                        body.Other(start, i);
                    }
                    else
                    {
                        return new StatementScan(StatementProblem.PositionalPlaceholder, i);
                    }

                    break;

                case '@' when i + 1 < sql.Length && IsNameChar(sql[i + 1]):
                    i = SkipName(sql, i + 1);
                    body.Other(start, i);
                    break;

                default:
                    if (char.IsWhiteSpace(c))
                    {
                        i++;
                    }
                    else if (IsWordChar(c))
                    {
                        while (++i < sql.Length && IsWordChar(sql[i]))
                        {
                        }

                        body.Word(start, i);
                    }
                    else
                    {
                        body.Punctuation(i);
                        i++;
                    }

                    break;
            }

            if (body.Problem is { } problem)
            {
                return new StatementScan(StatementProblem.StatementSeparator, problem.Index);
            }
        }

        return body.Finish() is { } unclosed
            ? new StatementScan(StatementProblem.StatementSeparator, unclosed.Index)
            : StatementScan.Clean;
    }

    private static string Position(int index) => "position " + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>Word characters as the SQL lexer reads them (keywords, identifiers, numbers).</summary>
    private static bool IsWordChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '$' || c >= '\u0080';

    private static bool IsExecutableComment(string sql, int start) =>
        start + 2 < sql.Length
        && (sql[start + 2] == '!'
            || (sql[start + 2] is 'M' or 'm' && start + 3 < sql.Length && sql[start + 3] == '!'));

    /// <summary>True when only whitespace and ordinary comments remain after a trailing <c>;</c>.</summary>
    private static bool OnlyCommentsFollow(string sql, int start)
    {
        var i = start;
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i]))
            {
                i++;
            }
            else if (sql[i] == '#' || IsDashComment(sql, i))
            {
                i = SkipLine(sql, i);
            }
            else if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*' && !IsExecutableComment(sql, i))
            {
                i = SkipBlockComment(sql, i);
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static int SkipQuoted(string sql, int start, char quote)
    {
        var backslashEscapes = quote != '`';
        var i = start + 1;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (backslashEscapes && c == '\\')
            {
                i += 2;
                continue;
            }

            i++;
            if (c == quote)
            {
                // A doubled quote is an escaped quote; scanning on handles it the same way.
                return i;
            }
        }

        return sql.Length;
    }

    private static bool IsDashComment(string sql, int i) =>
        i + 2 < sql.Length && sql[i] == '-' && sql[i + 1] == '-' && (sql[i + 2] <= ' ' || sql[i + 2] == '\x7F');

    private static int SkipLine(string sql, int start)
    {
        var end = sql.IndexOf('\n', start);
        return end < 0 ? sql.Length : end + 1;
    }

    private static int SkipBlockComment(string sql, int start)
    {
        var end = sql.IndexOf("*/", start + 2, StringComparison.Ordinal);
        return end < 0 ? sql.Length : end + 2;
    }

    private static int SkipName(string sql, int start)
    {
        var i = start;
        while (i < sql.Length && IsNameChar(sql[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsNameChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '$' || c >= '\u0080';
}
