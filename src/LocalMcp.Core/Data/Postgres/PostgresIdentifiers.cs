using System.Text;

namespace LocalMcp.Core.Data.Postgres;

/// <summary>One part of a possibly qualified name, and whether it was written in double quotes.</summary>
internal readonly record struct IdentifierPart(string Text, bool Quoted);

/// <summary>Parses <c>name</c> and <c>schema.name</c> with PostgreSQL's quoting rules.</summary>
internal static class PostgresIdentifiers
{
    /// <summary>
    /// Splits <paramref name="input"/> into dot-separated parts. A part is either a bare
    /// word, or text in double quotes with <c>""</c> standing for one quote. Returns null for
    /// empty input, empty parts, unbalanced quotes or text after a closing quote.
    /// Whitespace around parts is ignored.
    /// </summary>
    public static IReadOnlyList<IdentifierPart>? Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var parts = new List<IdentifierPart>();
        var i = 0;
        while (true)
        {
            SkipWhitespace(input, ref i);
            if (i >= input.Length)
            {
                return null;
            }

            if (input[i] == '"')
            {
                var sb = new StringBuilder();
                i++;
                var closed = false;
                while (i < input.Length)
                {
                    if (input[i] == '"')
                    {
                        if (i + 1 < input.Length && input[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            continue;
                        }

                        closed = true;
                        i++;
                        break;
                    }

                    sb.Append(input[i]);
                    i++;
                }

                if (!closed || sb.Length == 0)
                {
                    return null;
                }

                parts.Add(new IdentifierPart(sb.ToString(), Quoted: true));
            }
            else
            {
                var start = i;
                while (i < input.Length && input[i] != '.' && input[i] != '"' && !char.IsWhiteSpace(input[i]))
                {
                    i++;
                }

                if (i == start)
                {
                    return null;
                }

                parts.Add(new IdentifierPart(input[start..i], Quoted: false));
            }

            SkipWhitespace(input, ref i);
            if (i >= input.Length)
            {
                return parts;
            }

            if (input[i] != '.')
            {
                return null;
            }

            i++;
        }
    }

    /// <summary>
    /// The name a part stands for under PostgreSQL's rules: quoted parts as written,
    /// unquoted parts folded to lower case (ASCII letters only, as the server does for UTF-8).
    /// </summary>
    public static string Fold(IdentifierPart part) => part.Quoted ? part.Text : FoldAscii(part.Text);

    /// <summary>Double-quotes an identifier, doubling embedded quotes.</summary>
    public static string Quote(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>
    /// Qualified names to look up, most likely first, each fully quoted so the server does
    /// no further folding. The first follows PostgreSQL's rules. When a bare part has upper
    /// case letters a second candidate keeps them as written, so <c>Orders</c> also finds a
    /// table created as <c>"Orders"</c> (an agent often copies names from <c>db_tables</c>
    /// without quotes).
    /// </summary>
    public static IReadOnlyList<string> LookupCandidates(IReadOnlyList<IdentifierPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var folded = string.Join('.', parts.Select(p => Quote(Fold(p))));
        var exact = string.Join('.', parts.Select(p => Quote(p.Text)));
        return folded == exact ? [folded] : [folded, exact];
    }

    /// <summary>Same as <see cref="LookupCandidates"/> for one unqualified name, unquoted.</summary>
    public static IReadOnlyList<string> NameCandidates(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var parts = Parse(input);
        if (parts is not { Count: 1 })
        {
            return [input];
        }

        var part = parts[0];
        var folded = Fold(part);
        return folded == part.Text ? [folded] : [folded, part.Text];
    }

    private static string FoldAscii(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is >= 'A' and <= 'Z')
            {
                chars[i] = (char)(chars[i] + ('a' - 'A'));
            }
        }

        return new string(chars);
    }

    private static void SkipWhitespace(string input, ref int i)
    {
        while (i < input.Length && char.IsWhiteSpace(input[i]))
        {
            i++;
        }
    }
}
