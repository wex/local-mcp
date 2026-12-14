using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace.Excel;

/// <summary>
/// Excel's rules for a sheet name, which Excel enforces when it opens a workbook: 1-31
/// characters, none of <c>[ ] : * ? / \</c>, no control characters, not starting or ending with
/// an apostrophe, and not <c>History</c> (reserved, any case).
/// </summary>
internal static class ExcelSheetNames
{
    public const int MaxLength = 31;

    public const string Rule = "A sheet name has 1 to 31 characters, none of [ ] : * ? / \\ and no control characters, does not start or end with an apostrophe, and is not 'History'.";

    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength || name[0] == '\'' || name[^1] == '\'')
        {
            return false;
        }

        if (string.Equals(name, "History", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is '[' or ']' or ':' or '*' or '?' or '/' or '\\' || char.IsControl(c) || (!XlsxSheetWriter.IsXmlChar(c) && !IsPair(name, i)))
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                i++;
            }
        }

        return true;
    }

    /// <summary>The sheet to write: <paramref name="name"/>, or <see cref="XlsxSheetWriter.DefaultSheetName"/> when null; an invalid name is <see cref="ErrorCode.Usage"/>.</summary>
    public static string Require(string? name)
    {
        if (name is null)
        {
            return XlsxSheetWriter.DefaultSheetName;
        }

        if (!IsValid(name))
        {
            var shown = name.Length <= 40 ? name : string.Concat(name.AsSpan(0, 40), "...");
            throw new LocalMcpException(ErrorCode.Usage, $"'{shown}' cannot be an Excel sheet name. {Rule}");
        }

        return name;
    }

    private static bool IsPair(string name, int i) =>
        char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]);
}
