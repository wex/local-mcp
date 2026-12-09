using System.Text;

namespace LocalMcp.Core.Data.Sqlite;

/// <summary>
/// Parses <c>name</c> or <c>schema.name</c>, where each part is bare or quoted with
/// <c>"..."</c>, <c>`...`</c> or <c>[...]</c> as SQLite accepts.
/// </summary>
internal static class SqliteName
{
    public static bool TryParse(string text, out string? schema, out string name)
    {
        schema = null;
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var position = 0;
        if (!TryReadPart(text, ref position, out var first))
        {
            return false;
        }

        SkipWhite(text, ref position);
        if (position == text.Length)
        {
            name = first;
            return true;
        }

        if (text[position] != '.')
        {
            return false;
        }

        position++;
        if (!TryReadPart(text, ref position, out var second))
        {
            return false;
        }

        SkipWhite(text, ref position);
        if (position != text.Length)
        {
            return false;
        }

        schema = first;
        name = second;
        return true;
    }

    private static bool TryReadPart(string text, ref int position, out string part)
    {
        part = string.Empty;
        SkipWhite(text, ref position);
        if (position >= text.Length)
        {
            return false;
        }

        var open = text[position];
        var close = open switch
        {
            '"' => '"',
            '`' => '`',
            '[' => ']',
            _ => '\0',
        };

        if (close == '\0')
        {
            var start = position;
            while (position < text.Length && text[position] != '.' && !char.IsWhiteSpace(text[position]))
            {
                position++;
            }

            part = text[start..position];
            return part.Length > 0;
        }

        position++;
        var builder = new StringBuilder();
        while (position < text.Length)
        {
            var c = text[position++];
            if (c != close)
            {
                builder.Append(c);
                continue;
            }

            // A doubled closing quote is an escaped quote, except for [...].
            if (close != ']' && position < text.Length && text[position] == close)
            {
                builder.Append(c);
                position++;
                continue;
            }

            part = builder.ToString();
            return part.Length > 0;
        }

        return false;
    }

    private static void SkipWhite(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }
    }
}
