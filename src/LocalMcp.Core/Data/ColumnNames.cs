using System.Globalization;

namespace LocalMcp.Core.Data;

/// <summary>Makes result column names unique (Results.cs): later duplicates become <c>name_2</c>, <c>name_3</c>, ...</summary>
internal static class ColumnNames
{
    public static IReadOnlyList<string> MakeUnique(IReadOnlyList<string> names)
    {
        var original = new HashSet<string>(names, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new string[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            if (used.Add(name))
            {
                result[i] = name;
                continue;
            }

            // A suffixed name must not collide with a column that already has that name,
            // whether it comes earlier or later in the result.
            for (var n = 2; ; n++)
            {
                var candidate = string.Create(CultureInfo.InvariantCulture, $"{name}_{n}");
                if (!original.Contains(candidate) && used.Add(candidate))
                {
                    result[i] = candidate;
                    break;
                }
            }
        }

        return result;
    }
}
