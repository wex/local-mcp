using System.Globalization;
using System.Reflection;

namespace LocalMcp.App.Shell;

/// <summary>
/// This app's version as it is written into <c>project.json</c> (PLAN 7j), and the comparison
/// behind "this project was last opened by a newer local-mcp".
/// </summary>
public static class AppVersion
{
    /// <summary>The version of this build, without the commit hash the SDK appends: <c>0.10.0</c>, <c>0.10.0-beta.1</c>.</summary>
    public static string Current { get; } = Read(typeof(AppVersion).Assembly);

    /// <summary>
    /// Whether <paramref name="candidate"/> is a newer version than <paramref name="current"/>,
    /// by the rules of semantic versioning (build metadata ignored, a pre-release older than its
    /// release). False when either cannot be read as a version: a warning needs a reason.
    /// </summary>
    public static bool IsNewer(string? candidate, string? current) =>
        Parsed.TryParse(candidate, out var a) && Parsed.TryParse(current, out var b) && a.CompareTo(b) > 0;

    private static string Read(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? version[..plus] : version;
    }

    private readonly record struct Parsed(long[] Numbers, string[] PreRelease) : IComparable<Parsed>
    {
        public static bool TryParse(string? text, out Parsed parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var value = text.Trim();
            if (value.StartsWith('v') || value.StartsWith('V'))
            {
                value = value[1..];
            }

            var plus = value.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0)
            {
                value = value[..plus];
            }

            var dash = value.IndexOf('-', StringComparison.Ordinal);
            var core = dash >= 0 ? value[..dash] : value;
            var preRelease = dash >= 0 ? value[(dash + 1)..].Split('.') : [];
            var parts = core.Split('.');
            if (parts.Length is 0 or > 4 || preRelease.Any(p => p.Length == 0))
            {
                return false;
            }

            var numbers = new long[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!IsDigits(parts[i]) || !long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                {
                    return false;
                }
            }

            parsed = new Parsed(numbers, preRelease);
            return true;
        }

        public int CompareTo(Parsed other)
        {
            for (var i = 0; i < Math.Max(Numbers.Length, other.Numbers.Length); i++)
            {
                var mine = i < Numbers.Length ? Numbers[i] : 0;
                var theirs = i < other.Numbers.Length ? other.Numbers[i] : 0;
                if (mine != theirs)
                {
                    return mine.CompareTo(theirs);
                }
            }

            // A release is newer than any of its pre-releases.
            if (PreRelease.Length == 0 || other.PreRelease.Length == 0)
            {
                return other.PreRelease.Length.CompareTo(PreRelease.Length);
            }

            for (var i = 0; i < Math.Min(PreRelease.Length, other.PreRelease.Length); i++)
            {
                var order = CompareIdentifiers(PreRelease[i], other.PreRelease[i]);
                if (order != 0)
                {
                    return order;
                }
            }

            return PreRelease.Length.CompareTo(other.PreRelease.Length);
        }

        private static int CompareIdentifiers(string a, string b)
        {
            var aIsNumber = IsDigits(a) && long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            var bIsNumber = IsDigits(b) && long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            if (aIsNumber && bIsNumber)
            {
                return long.Parse(a, CultureInfo.InvariantCulture).CompareTo(long.Parse(b, CultureInfo.InvariantCulture));
            }

            // Numeric identifiers are older than alphanumeric ones.
            if (aIsNumber != bIsNumber)
            {
                return aIsNumber ? -1 : 1;
            }

            return Math.Sign(string.CompareOrdinal(a, b));
        }

        private static bool IsDigits(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);
    }
}
