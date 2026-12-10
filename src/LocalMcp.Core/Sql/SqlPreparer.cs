using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Sql;

/// <summary>
/// A small hand-written SQL lexer (SPEC 5). It recognises string literals, quoted identifiers,
/// comments and PostgreSQL dollar quoting well enough to find statement-ending <c>;</c> and
/// <c>?</c> placeholders. It is not a parser and not a security boundary.
/// </summary>
/// <remarks>
/// Lexing rules per dialect:
/// <list type="bullet">
/// <item>PostgreSQL: <c>'...'</c> with <c>''</c> (standard_conforming_strings on, the default
/// since 9.1); <c>E'...'</c> with backslash escapes; <c>"..."</c> identifiers; <c>$$...$$</c>
/// and <c>$tag$...$tag$</c>; <c>--</c> and nested <c>/* */</c> comments. <c>U&amp;'...'</c>,
/// <c>B'...'</c> and <c>X'...'</c> lex like plain strings.</item>
/// <item>MySQL: <c>'...'</c> and <c>"..."</c> strings with doubled quotes and backslash
/// escapes; <c>`...`</c> identifiers; <c>#</c> comments; <c>--</c> comments only when followed
/// by whitespace, a control character or the end; non-nested <c>/* */</c> comments.
/// Executable comments (<c>/*! */</c>, <c>/*M! */</c>) are rejected, because the server runs
/// their content and the statement would not be what the lexer sees.</item>
/// <item>SQLite: <c>'...'</c> strings; <c>"..."</c>, <c>[...]</c> and <c>`...`</c> identifiers;
/// <c>--</c> and non-nested <c>/* */</c> comments.</item>
/// </list>
/// A <c>;</c> inside the body of a routine or trigger (SQLite <c>CREATE TRIGGER ... BEGIN ...;
/// END</c>, PostgreSQL <c>BEGIN ATOMIC ... END</c>, MySQL and MariaDB <c>CREATE
/// PROCEDURE|FUNCTION|TRIGGER|EVENT</c> with <c>BEGIN ... END</c> and the blocks inside it) does
/// not end the statement; <see cref="StatementBodyTracker"/> has the rule. Anywhere else a
/// <c>;</c> followed by more SQL is a second statement.
/// </remarks>
public sealed class SqlPreparer : ISqlPreparer
{
    /// <inheritdoc />
    public PreparedSql Prepare(string sql, SqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (!Enum.IsDefined(dialect))
        {
            throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unknown SQL dialect.");
        }

        return new Lexer(sql, dialect).Run();
    }

    private sealed class Lexer(string sql, SqlDialect dialect)
    {
        private readonly StringBuilder _text = new(sql.Length + 16);
        private StatementBodyTracker _body = null!;
        private int _pos;
        private int _parameters;
        private bool _hasContent;

        // Index in sql of the ';' that ended the statement, and the output length at that point.
        private int _terminator = -1;
        private int _textLengthAtTerminator = -1;

        public PreparedSql Run()
        {
            _body = new StatementBodyTracker(sql, dialect, Location);
            while (_pos < sql.Length)
            {
                var c = sql[_pos];
                if (char.IsWhiteSpace(c))
                {
                    Copy(1);
                    continue;
                }

                var comment = CommentLength();
                if (comment > 0)
                {
                    Copy(comment);
                    continue;
                }

                if (_terminator >= 0)
                {
                    var hint = _body.StartsWithCreate
                        ? " A ';' is part of the statement only inside the BEGIN ... END body of CREATE PROCEDURE, FUNCTION, TRIGGER or EVENT "
                          + "(PostgreSQL: BEGIN ATOMIC ... END or a $$ body)."
                        : string.Empty;
                    throw Usage(
                        $"Only one statement is allowed, but more SQL follows the ';' at {Location(_terminator)}. "
                        + "Send each statement in its own call; one trailing ';' is fine." + hint);
                }

                if (c == ';')
                {
                    if (!_hasContent)
                    {
                        throw Usage($"Empty statement before the ';' at {Location(_pos)}. Send exactly one statement.");
                    }

                    var inside = _body.Semicolon(_pos);
                    ThrowIfBodyProblem();
                    if (inside)
                    {
                        Copy(1);
                        continue;
                    }

                    _terminator = _pos;
                    _textLengthAtTerminator = _text.Length;
                    _pos++;
                    continue;
                }

                _hasContent = true;
                Token(c);
                ThrowIfBodyProblem();
            }

            if (!_hasContent)
            {
                throw Usage("No SQL statement found: the text is empty or contains only whitespace and comments.");
            }

            if (_body.Finish() is { } problem)
            {
                throw Usage(problem.Message);
            }

            if (_textLengthAtTerminator >= 0)
            {
                _text.Length = _textLengthAtTerminator;
            }

            return new PreparedSql(_text.ToString().TrimEnd(), _parameters);
        }

        private void ThrowIfBodyProblem()
        {
            if (_body.Problem is { } problem)
            {
                throw Usage(problem.Message);
            }
        }

        private void Token(char c)
        {
            var start = _pos;
            switch (c)
            {
                case '\'':
                    CopyQuoted(QuotedLength(_pos, '\'', backslash: dialect == SqlDialect.MySql, "string literal"));
                    break;
                case '"':
                    CopyQuoted(dialect == SqlDialect.MySql
                        ? QuotedLength(_pos, '"', backslash: true, "string literal")
                        : QuotedLength(_pos, '"', backslash: false, "quoted identifier"));
                    break;
                case '`' when dialect != SqlDialect.PostgreSql:
                    CopyQuoted(QuotedLength(_pos, '`', backslash: false, "quoted identifier"));
                    break;
                case '[' when dialect == SqlDialect.Sqlite:
                    CopyQuoted(QuotedLength(_pos, ']', backslash: false, "quoted identifier", doubled: false));
                    break;
                case '$' when dialect == SqlDialect.PostgreSql:
                    var dollar = DollarQuoteLength();
                    if (dollar > 1)
                    {
                        CopyQuoted(dollar);
                    }
                    else
                    {
                        _body.Punctuation(_pos);
                        Copy(1);
                    }

                    break;
                case '?':
                    Placeholder();
                    _body.Other(start, _pos);
                    break;
                case '@' or ':' or '#' when IsVariable(c):
                    // MySQL @user_variable and SQLite @name / :name / #name parameters: never keywords.
                    var end = _pos + 1;
                    while (end < sql.Length && (IsWordChar(sql[end]) || (dialect == SqlDialect.MySql && sql[end] == '.')))
                    {
                        end++;
                    }

                    _body.Other(start, end);
                    Copy(end - start);
                    break;
                default:
                    if (IsWordStart(c))
                    {
                        Word();
                    }
                    else
                    {
                        _body.Punctuation(_pos);
                        Copy(1);
                    }

                    break;
            }
        }

        private bool IsVariable(char c) =>
            _pos + 1 < sql.Length
            && IsWordChar(sql[_pos + 1])
            && (dialect == SqlDialect.Sqlite || (dialect == SqlDialect.MySql && c == '@'));

        private void CopyQuoted(int length)
        {
            _body.Quoted(_pos, _pos + length);
            Copy(length);
        }

        private void Placeholder()
        {
            if (_pos + 1 < sql.Length && sql[_pos + 1] == '?')
            {
                _text.Append('?');
                _pos += 2;
                return;
            }

            _parameters++;
            _text.Append(dialect == SqlDialect.PostgreSql ? "$" : "@p").Append(_parameters.ToString(CultureInfo.InvariantCulture));
            _pos++;
        }

        /// <summary>Keywords, identifiers and numbers, copied whole so a quote after one is seen in context.</summary>
        private void Word()
        {
            var start = _pos;
            var end = _pos + 1;
            while (end < sql.Length && IsWordChar(sql[end]))
            {
                end++;
            }

            _body.Word(start, end);
            Copy(end - start);

            // PostgreSQL E'...' (or e'...'): the E must be a word of its own, so date'...' stays a plain string.
            if (dialect == SqlDialect.PostgreSql
                && end - start == 1
                && sql[start] is 'E' or 'e'
                && _pos < sql.Length
                && sql[_pos] == '\'')
            {
                CopyQuoted(QuotedLength(_pos, '\'', backslash: true, "escape string literal"));
            }
        }

        /// <summary>Length of the comment at the current position, or 0 when there is none.</summary>
        private int CommentLength()
        {
            var c = sql[_pos];
            var next = _pos + 1 < sql.Length ? sql[_pos + 1] : '\0';

            if (c == '-' && next == '-' && (dialect != SqlDialect.MySql || MySqlDashCommentFollows(_pos + 2)))
            {
                return LineCommentLength();
            }

            if (c == '#' && dialect == SqlDialect.MySql)
            {
                return LineCommentLength();
            }

            if (c == '/' && next == '*')
            {
                if (dialect == SqlDialect.MySql && IsMySqlExecutableComment(_pos + 2))
                {
                    throw Usage(
                        $"MySQL executable comment ('/*!' or '/*M!') at {Location(_pos)}: the server runs its content as SQL, " +
                        "so it is not allowed. Write the SQL without the comment.");
                }

                return BlockCommentLength(nested: dialect == SqlDialect.PostgreSql);
            }

            return 0;
        }

        /// <summary><c>/*!</c> (MySQL and MariaDB) or <c>/*M!</c> (MariaDB) starting at <paramref name="index"/> after the <c>/*</c>.</summary>
        private bool IsMySqlExecutableComment(int index) =>
            (index < sql.Length && sql[index] == '!') ||
            (index + 1 < sql.Length && sql[index] == 'M' && sql[index + 1] == '!');

        /// <summary>MySQL needs whitespace or a control character after <c>--</c> (the end of input counts).</summary>
        private bool MySqlDashCommentFollows(int index) =>
            index >= sql.Length || char.IsWhiteSpace(sql[index]) || char.IsControl(sql[index]);

        private int LineCommentLength()
        {
            var end = sql.IndexOf('\n', _pos);
            return (end < 0 ? sql.Length : end) - _pos;
        }

        private int BlockCommentLength(bool nested)
        {
            var depth = 1;
            var i = _pos + 2;
            while (i + 1 < sql.Length)
            {
                if (sql[i] == '*' && sql[i + 1] == '/')
                {
                    i += 2;
                    if (--depth == 0)
                    {
                        return i - _pos;
                    }
                }
                else if (nested && sql[i] == '/' && sql[i + 1] == '*')
                {
                    depth++;
                    i += 2;
                }
                else
                {
                    i++;
                }
            }

            throw Usage($"Unterminated block comment starting at {Location(_pos)}: add the closing '*/'.");
        }

        /// <summary>
        /// Length of a quoted token whose opening character is at <paramref name="start"/> and that
        /// ends at <paramref name="close"/>. A doubled closing character, and with
        /// <paramref name="backslash"/> any backslash-escaped character, does not end it.
        /// </summary>
        private int QuotedLength(int start, char close, bool backslash, string what, bool doubled = true)
        {
            var i = start + 1;
            while (i < sql.Length)
            {
                var c = sql[i];
                if (backslash && c == '\\')
                {
                    i += 2;
                }
                else if (c == close)
                {
                    if (doubled && i + 1 < sql.Length && sql[i + 1] == close)
                    {
                        i += 2;
                    }
                    else
                    {
                        return i + 1 - start;
                    }
                }
                else
                {
                    i++;
                }
            }

            var hint = backslash ? $" (a backslash escapes the next character in this {what})" : string.Empty;
            throw Usage($"Unterminated {what} starting at {Location(start)}: add the closing {close}{hint}.");
        }

        /// <summary>
        /// Length of a PostgreSQL dollar-quoted string at the current <c>$</c>, or 1 when the
        /// <c>$</c> does not open one (for example <c>$1</c>).
        /// </summary>
        private int DollarQuoteLength()
        {
            var i = _pos + 1;
            if (i < sql.Length && IsTagStart(sql[i]))
            {
                i++;
                while (i < sql.Length && (IsTagStart(sql[i]) || char.IsAsciiDigit(sql[i])))
                {
                    i++;
                }
            }

            if (i >= sql.Length || sql[i] != '$')
            {
                return 1;
            }

            var delimiter = sql[_pos..(i + 1)];
            var close = sql.IndexOf(delimiter, i + 1, StringComparison.Ordinal);
            if (close < 0)
            {
                throw Usage($"Unterminated dollar-quoted string starting at {Location(_pos)}: add the closing {delimiter}.");
            }

            return close + delimiter.Length - _pos;
        }

        private bool IsWordStart(char c) => IsWordChar(c) && !(c == '$' && dialect == SqlDialect.PostgreSql);

        private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' || c >= '\u0080';

        private static bool IsTagStart(char c) => char.IsAsciiLetter(c) || c == '_' || c >= '\u0080';

        private void Copy(int length)
        {
            _text.Append(sql, _pos, length);
            _pos += length;
        }

        private string Location(int index)
        {
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < index; i++)
            {
                if (sql[i] == '\n')
                {
                    line++;
                    lineStart = i + 1;
                }
            }

            return string.Create(CultureInfo.InvariantCulture, $"line {line}, column {index - lineStart + 1}");
        }

        private static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
    }
}
