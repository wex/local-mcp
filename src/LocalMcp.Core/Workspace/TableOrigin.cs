using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// Where the rows of one table of a session's workspace may have come from (WP 6B, SPEC 9.2).
/// </summary>
/// <param name="Profiles">Profiles whose rows may be in the table, once each by id, ordered by name.</param>
/// <param name="External">
/// Rows may have come from outside the profiles: a file (<c>workspace_import</c>, a DuckDB file,
/// a project package) or a saved workspace without a record. Data property: it spreads to the
/// tables a statement may have written, like <paramref name="Profiles"/>.
/// </param>
/// <param name="Created">
/// The table was created by an agent's SQL. A property of the table, not of the data: it stays
/// with the table (also across a rename) but does not spread to other tables.
/// </param>
internal sealed record TableOrigin(IReadOnlyList<SourceProfile> Profiles, bool External, bool Created)
{
    /// <summary>Nothing yet: the start of a workspace's accumulated origin.</summary>
    public static TableOrigin None { get; } = new([], false, false);

    /// <summary>Rows from a file or anything else outside the profiles.</summary>
    public static TableOrigin Unknown { get; } = new([], true, false);

    /// <summary>Rows loaded from <paramref name="profile"/>.</summary>
    public static TableOrigin From(SourceProfile profile) => new([profile], false, false);

    /// <summary>The origin a saved workspace recorded for a table.</summary>
    public static TableOrigin From(TableSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new(Normalise(source.Profiles), source.UnknownOrigin, false);
    }

    /// <summary>True when the table's rows may come from anywhere but the profiles.</summary>
    public bool UnknownOrigin => External || Created;

    /// <summary>This table after rows from <paramref name="data"/> may have been written into it.</summary>
    public TableOrigin Absorb(TableOrigin data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new(Normalise(Profiles.Concat(data.Profiles)), External || data.External, Created);
    }

    public TableSource ToSource(string table) => new(table, Profiles, UnknownOrigin);

    private static List<SourceProfile> Normalise(IEnumerable<SourceProfile> profiles) =>
        profiles.DistinctBy(p => p.Id).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToList();
}

/// <summary>What one agent statement may do to the workspace's tables (see <see cref="StatementEffects"/>).</summary>
internal enum StatementEffect
{
    /// <summary>Reads only: no table changes.</summary>
    Read,

    /// <summary>
    /// <c>CREATE</c> or <c>DROP</c>: may create or remove tables, but writes no rows into a table
    /// that existed before (<c>CREATE OR REPLACE</c> makes a new table).
    /// </summary>
    Define,

    /// <summary>Anything else: may create tables and write rows from any table into any other.</summary>
    Other,
}

/// <summary>
/// Classifies an agent statement for source tracking by its leading keyword. Errs towards
/// <see cref="StatementEffect.Other"/>: only plain reads (<c>SELECT</c>, <c>FROM</c>,
/// <c>VALUES</c>, <c>TABLE</c>, <c>DESCRIBE</c>, <c>SHOW</c>, <c>SUMMARIZE</c>, and a
/// <c>WITH</c> list followed by one of the first four) are reads, and <c>CREATE</c> and
/// <c>DROP</c> only define (DuckDB has no triggers, and <c>CREATE ... AS</c> fills only the new table).
/// Checked on DuckDB 1.5.6: a <c>WITH</c> list may be followed by <c>INSERT</c>, a CTE cannot
/// hold a data-modifying statement, a subquery cannot be one, <c>SELECT INTO</c> is refused and
/// <c>query()</c> accepts only a <c>SELECT</c>; so a statement that starts as a read cannot
/// write. Anything this reader does not follow exactly (dollar quoting, escape strings,
/// unbalanced brackets) is <see cref="StatementEffect.Other"/>.
/// </summary>
internal static class StatementEffects
{
    private static readonly HashSet<string> Reads = new(["SELECT", "FROM", "VALUES", "TABLE", "DESCRIBE", "DESC", "SHOW", "SUMMARIZE"], StringComparer.Ordinal);

    private static readonly HashSet<string> ReadsAfterWith = new(["SELECT", "FROM", "VALUES", "TABLE"], StringComparer.Ordinal);

    public static StatementEffect Classify(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var reader = new Reader(sql);
        var first = reader.Word();
        if (first is null)
        {
            return StatementEffect.Other;
        }

        if (first is "CREATE" or "DROP")
        {
            return StatementEffect.Define;
        }

        if (first != "WITH")
        {
            return Reads.Contains(first) ? StatementEffect.Read : StatementEffect.Other;
        }

        // WITH [RECURSIVE] name [(columns)] [USING KEY (columns)] AS [NOT] [MATERIALIZED] (query) [, ...] main
        var name = reader.NameOrWord();
        if (name == "RECURSIVE")
        {
            name = reader.NameOrWord();
        }

        while (true)
        {
            if (name is null)
            {
                return StatementEffect.Other;
            }

            if (reader.Peek() == '(' && !reader.SkipGroup())
            {
                return StatementEffect.Other;
            }

            var word = reader.Word();
            if (word == "USING")
            {
                if (reader.Word() != "KEY" || reader.Peek() != '(' || !reader.SkipGroup())
                {
                    return StatementEffect.Other;
                }

                word = reader.Word();
            }

            if (word != "AS")
            {
                return StatementEffect.Other;
            }

            if (reader.Peek() != '(')
            {
                word = reader.Word();
                if (word == "NOT")
                {
                    word = reader.Word();
                }

                if (word != "MATERIALIZED" || reader.Peek() != '(')
                {
                    return StatementEffect.Other;
                }
            }

            if (!reader.SkipGroup())
            {
                return StatementEffect.Other;
            }

            if (reader.Peek() != ',')
            {
                break;
            }

            reader.Take();
            name = reader.NameOrWord();
        }

        var main = reader.Word();
        return main is not null && ReadsAfterWith.Contains(main) ? StatementEffect.Read : StatementEffect.Other;
    }

    /// <summary>A forward-only reader of SQL text that skips whitespace and comments.</summary>
    private sealed class Reader(string text)
    {
        private int _position;

        /// <summary>The next character after whitespace and comments, or '\0' at the end (or in an unclosed comment).</summary>
        public char Peek()
        {
            SkipTrivia();
            return _position < text.Length ? text[_position] : '\0';
        }

        public void Take() => _position++;

        /// <summary>The next unquoted word, upper case, or null when the next token is not one.</summary>
        public string? Word()
        {
            var c = Peek();
            if (!(char.IsAsciiLetter(c) || c == '_'))
            {
                return null;
            }

            var start = _position;
            while (_position < text.Length && (char.IsAsciiLetterOrDigit(text[_position]) || text[_position] is '_' or '$'))
            {
                _position++;
            }

            return text[start.._position].ToUpperInvariant();
        }

        /// <summary>A word, or a quoted identifier (returned as an empty string so it never matches a keyword).</summary>
        public string? NameOrWord()
        {
            if (Peek() != '"')
            {
                return Word();
            }

            return SkipQuoted('"') ? string.Empty : null;
        }

        /// <summary>Skips a bracketed group, with nested brackets, strings, identifiers and comments; false when it cannot be followed.</summary>
        public bool SkipGroup()
        {
            if (Peek() != '(')
            {
                return false;
            }

            var depth = 0;
            while (true)
            {
                var c = Peek();
                switch (c)
                {
                    case '\0':
                        return false;
                    case '(':
                        depth++;
                        _position++;
                        break;
                    case ')':
                        depth--;
                        _position++;
                        if (depth == 0)
                        {
                            return true;
                        }

                        break;
                    case '\'':
                        // An escape string (E'...') would treat a backslash specially: not followed.
                        if (_position > 0 && text[_position - 1] is 'e' or 'E' || !SkipQuoted('\''))
                        {
                            return false;
                        }

                        break;
                    case '"':
                        if (!SkipQuoted('"'))
                        {
                            return false;
                        }

                        break;
                    case '$':
                        // $1, $2, ...: a parameter. Anything else is dollar quoting, which is not followed.
                        if (_position + 1 >= text.Length || !char.IsAsciiDigit(text[_position + 1]))
                        {
                            return false;
                        }

                        _position++;
                        break;
                    default:
                        _position++;
                        break;
                }
            }
        }

        /// <summary>Skips '...' or "..." with doubled quotes inside; false when unclosed.</summary>
        private bool SkipQuoted(char quote)
        {
            _position++;
            while (_position < text.Length)
            {
                if (text[_position] == quote)
                {
                    if (_position + 1 < text.Length && text[_position + 1] == quote)
                    {
                        _position += 2;
                        continue;
                    }

                    _position++;
                    return true;
                }

                _position++;
            }

            return false;
        }

        private void SkipTrivia()
        {
            while (_position < text.Length)
            {
                var c = text[_position];
                if (char.IsWhiteSpace(c))
                {
                    _position++;
                }
                else if (c == '-' && _position + 1 < text.Length && text[_position + 1] == '-')
                {
                    var end = text.IndexOf('\n', _position);
                    _position = end < 0 ? text.Length : end + 1;
                }
                else if (c == '/' && _position + 1 < text.Length && text[_position + 1] == '*')
                {
                    var depth = 0;
                    while (_position < text.Length)
                    {
                        if (text[_position] == '/' && _position + 1 < text.Length && text[_position + 1] == '*')
                        {
                            depth++;
                            _position += 2;
                        }
                        else if (text[_position] == '*' && _position + 1 < text.Length && text[_position + 1] == '/')
                        {
                            depth--;
                            _position += 2;
                            if (depth == 0)
                            {
                                break;
                            }
                        }
                        else
                        {
                            _position++;
                        }
                    }

                    if (depth != 0)
                    {
                        _position = text.Length;
                    }
                }
                else
                {
                    return;
                }
            }
        }
    }
}
