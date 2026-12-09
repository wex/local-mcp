using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Data.MySql;

/// <summary>Parsing of <c>table</c> / <c>db.table</c> names as agents write them.</summary>
internal static class MySqlIdentifiers
{
    /// <summary>
    /// Splits <c>name</c> or <c>schema.name</c>. Each part is bare or quoted with backticks
    /// (<c>``</c> is a literal backtick) or, for convenience, double quotes. A dot inside a
    /// quoted part belongs to the name. Throws <see cref="ErrorCode.Usage"/> for anything else.
    /// </summary>
    public static (string? Schema, string Name) ParseQualifiedName(string input)
    {
        var parts = SplitParts(input);
        return parts.Count switch
        {
            1 => (null, parts[0]),
            2 => (parts[0], parts[1]),
            _ => throw Invalid(input),
        };
    }

    /// <summary>A schema name, bare or quoted.</summary>
    public static string ParseSingleName(string input)
    {
        var parts = SplitParts(input);
        return parts.Count == 1 ? parts[0] : throw Invalid(input);
    }

    /// <summary>
    /// Upper-cases a COLUMN_TYPE such as <c>enum('a','B') unsigned</c> without touching the
    /// quoted values: <c>ENUM('a','B') UNSIGNED</c>.
    /// </summary>
    public static string UpperOutsideQuotes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new StringBuilder(text.Length);
        var inQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuote)
            {
                result.Append(c);
                if (c == '\\' && i + 1 < text.Length)
                {
                    result.Append(text[++i]);
                }
                else if (c == '\'')
                {
                    inQuote = false;
                }
            }
            else
            {
                if (c == '\'')
                {
                    inQuote = true;
                }

                result.Append(char.ToUpperInvariant(c));
            }
        }

        return result.ToString();
    }

    private static List<string> SplitParts(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var text = input.Trim();
        var parts = new List<string>();
        var i = 0;
        while (true)
        {
            if (i >= text.Length)
            {
                throw Invalid(input);
            }

            string part;
            if (text[i] is '`' or '"')
            {
                var quote = text[i];
                var sb = new StringBuilder();
                i++;
                var closed = false;
                while (i < text.Length)
                {
                    if (text[i] == quote)
                    {
                        if (i + 1 < text.Length && text[i + 1] == quote)
                        {
                            sb.Append(quote);
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    sb.Append(text[i++]);
                }

                if (!closed)
                {
                    throw Invalid(input);
                }

                part = sb.ToString();
            }
            else
            {
                var start = i;
                while (i < text.Length && text[i] != '.')
                {
                    if (text[i] is '`' or '"' || char.IsWhiteSpace(text[i]))
                    {
                        throw Invalid(input);
                    }

                    i++;
                }

                part = text[start..i];
            }

            if (part.Length == 0)
            {
                throw Invalid(input);
            }

            parts.Add(part);
            if (i == text.Length)
            {
                return parts;
            }

            if (text[i] != '.')
            {
                throw Invalid(input);
            }

            i++;
        }
    }

    private static LocalMcpException Invalid(string input) =>
        new(ErrorCode.Usage, $"'{input}' is not a valid table name; use name, db.name or `db`.`name`.");
}
