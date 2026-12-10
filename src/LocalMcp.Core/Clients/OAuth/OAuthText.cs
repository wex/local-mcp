using System.Globalization;
using System.Text;

namespace LocalMcp.Core.Clients.OAuth;

/// <summary>Cleans text a client supplies about itself (its name) before the app shows or stores it.</summary>
public static class OAuthText
{
    /// <summary>Longest client name kept; longer ones are cut.</summary>
    public const int MaxNameLength = 100;

    /// <summary>
    /// <paramref name="name"/> without control, format (bidirectional overrides, zero-width) or
    /// line-separator characters, whitespace collapsed, at most <see cref="MaxNameLength"/>
    /// characters; null when nothing is left.
    /// </summary>
    public static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(name.Length, MaxNameLength));
        var space = false;
        foreach (var rune in name.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned)
            {
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            if (builder.Length + rune.Utf16SequenceLength > MaxNameLength)
            {
                break;
            }

            builder.Append(rune.ToString());
        }

        return builder.Length == 0 ? null : builder.ToString();
    }
}
