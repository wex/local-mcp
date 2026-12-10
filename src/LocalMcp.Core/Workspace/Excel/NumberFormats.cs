namespace LocalMcp.Core.Workspace.Excel;

/// <summary>
/// Tells from a cell's number format whether its number is a date or time. Excel stores dates
/// as numbers (days since its epoch) and only the format says otherwise.
/// </summary>
internal static class NumberFormats
{
    /// <summary>
    /// Built-in formats that show a date or time: 14-17 dates, 18-21 times, 22 date and time,
    /// 45-47 elapsed times (mm:ss, [h]:mm:ss, mm:ss.0).
    /// </summary>
    public static bool IsBuiltInDate(uint id) => id is (>= 14 and <= 22) or (>= 45 and <= 47);

    /// <summary>
    /// True when a custom format code has a date or time token (y, m, d, h, s, or an elapsed
    /// <c>[h]</c>, <c>[mm]</c>, <c>[ss]</c>) outside quoted text, escaped characters, fill and
    /// padding characters, and bracketed colours or conditions. <c>General</c>, <c>@</c>, plain
    /// number formats and scientific <c>E+</c> are not dates.
    /// </summary>
    public static bool IsDateFormat(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return false;
        }

        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            switch (c)
            {
                case '"':
                    var close = code.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        return false;
                    }

                    i = close;
                    break;
                case '\\' or '_' or '*':
                    // An escaped character, or the character after _ (padding) or * (fill).
                    i++;
                    break;
                case '[':
                    var end = code.IndexOf(']', i + 1);
                    if (end < 0)
                    {
                        return false;
                    }

                    if (IsElapsed(code.AsSpan(i + 1, end - i - 1)))
                    {
                        return true;
                    }

                    i = end;
                    break;
                case 'y' or 'Y' or 'm' or 'M' or 'd' or 'D' or 'h' or 'H' or 's' or 'S':
                    return true;
                default:
                    break;
            }
        }

        return false;
    }

    private static bool IsElapsed(ReadOnlySpan<char> inside)
    {
        if (inside.IsEmpty)
        {
            return false;
        }

        var first = char.ToLowerInvariant(inside[0]);
        if (first is not ('h' or 'm' or 's'))
        {
            return false;
        }

        foreach (var c in inside)
        {
            if (char.ToLowerInvariant(c) != first)
            {
                return false;
            }
        }

        return true;
    }
}
