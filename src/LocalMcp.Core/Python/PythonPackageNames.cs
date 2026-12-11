using System.Text.RegularExpressions;

namespace LocalMcp.Core.Python;

/// <summary>Python project names: PEP 508 validity and PEP 503 normalisation.</summary>
public static partial class PythonPackageNames
{
    /// <summary>Longest name accepted (PyPI's own limit is far below this).</summary>
    public const int MaxLength = 200;

    /// <summary>Whether <paramref name="name"/> is a valid PEP 508 project name (ASCII letters, digits, <c>-_.</c>, starting and ending with a letter or digit).</summary>
    public static bool IsValid(string? name) =>
        name is { Length: > 0 and <= MaxLength } && ValidName().IsMatch(name);

    /// <summary>The PEP 503 form: lower case, every run of <c>-</c>, <c>_</c> and <c>.</c> as one <c>-</c>.</summary>
    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Separators().Replace(name, "-").ToLowerInvariant();
    }

    [GeneratedRegex(@"^([A-Za-z0-9]|[A-Za-z0-9][A-Za-z0-9._-]*[A-Za-z0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();

    [GeneratedRegex("[-_.]+", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();
}
