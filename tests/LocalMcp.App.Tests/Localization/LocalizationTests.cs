using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LocalMcp.App.Localization;

namespace LocalMcp.App.Tests.Localization;

/// <summary>
/// Keeps the Finnish UI complete (PLAN 7d): every key the app uses exists in English and
/// Finnish with the same placeholders, and XAML has no literal text outside the files still
/// listed in <c>NotYetTranslated.txt</c> (the Wave 6 packages empty that list). The same holds
/// for Core's text the UI shows (<c>Core/Localization/Strings.resx</c>, PLAN 7e).
/// </summary>
public sealed partial class LocalizationTests
{
    private static readonly string Root = FindRepositoryRoot();
    private static readonly string AppSource = Path.Combine(Root, "src", "LocalMcp.App");
    private static readonly string CoreResources = Path.Combine(Root, "src", "LocalMcp.Core", "Localization", "Strings.resx");

    [Theory]
    [InlineData(null, "fi-FI", "fi-FI")]
    [InlineData(null, "fi", "fi-FI")]
    [InlineData(null, "sv-SE", "en-US")]
    [InlineData(null, "en-GB", "en-US")]
    [InlineData("en", "fi-FI", "en-US")]
    [InlineData("fi", "en-US", "fi-FI")]
    [InlineData("FI", "en-US", "fi-FI")]
    [InlineData("de", "fi-FI", "fi-FI")]
    public void The_ui_language_follows_windows_unless_the_user_chose_one(string? setting, string windows, string expected)
    {
        Assert.Equal(expected, UiLanguage.Resolve(setting, CultureInfo.GetCultureInfo(windows)).Name);
    }

    [Fact]
    public void Text_comes_from_the_resources_of_the_current_ui_culture()
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fi-FI");
            Assert.Equal("Peruuta", T.Get("Common.Cancel"));
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.Equal("Cancel", T.Get("Common.Cancel"));
            Assert.Equal("[[Common.NoSuchKey]]", T.Get("Common.NoSuchKey"));
            Assert.Equal("[[NoArea]]", T.Get("NoArea"));
            Assert.Equal("[[Nowhere.Key]]", T.Get("Nowhere.Key"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [Fact]
    public void Every_key_the_app_uses_exists_in_english_and_finnish()
    {
        var problems = new List<string>();
        foreach (var (key, file) in UsedKeys())
        {
            var dot = key.IndexOf('.', StringComparison.Ordinal);
            var (english, finnish) = dot > 0 ? Resources(key[..dot]) : (null, null);
            var name = dot > 0 ? key[(dot + 1)..] : key;
            if (english is null || !english.ContainsKey(name))
            {
                problems.Add($"{file}: '{key}' is not in the English resources ({ResourcePath(key[..Math.Max(dot, 0)], null)}).");
            }
            else if (finnish is null || !finnish.TryGetValue(name, out var fi) || string.IsNullOrWhiteSpace(fi))
            {
                problems.Add($"{file}: '{key}' has no Finnish text.");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    }

    [Fact]
    public void Finnish_texts_have_the_same_placeholders_as_english()
    {
        var problems = new List<string>();
        foreach (var english in Directory.EnumerateFiles(AppSource, "Strings.resx", SearchOption.AllDirectories).Where(NotBuildOutput).Append(CoreResources))
        {
            var finnishPath = Path.ChangeExtension(english, null) + ".fi.resx";
            if (!File.Exists(finnishPath))
            {
                problems.Add($"{Relative(english)} has no Finnish file (Strings.fi.resx).");
                continue;
            }

            var en = Read(english);
            var fi = Read(finnishPath);
            foreach (var (name, text) in en)
            {
                if (!fi.TryGetValue(name, out var translated) || string.IsNullOrWhiteSpace(translated))
                {
                    problems.Add($"{Relative(finnishPath)}: '{name}' is missing.");
                }
                else if (!Placeholders(text).SetEquals(Placeholders(translated)))
                {
                    problems.Add($"{Relative(finnishPath)}: '{name}' has placeholders {string.Join(",", Placeholders(translated))}, English has {string.Join(",", Placeholders(text))}.");
                }
            }

            problems.AddRange(fi.Keys.Except(en.Keys).Select(extra => $"{Relative(finnishPath)}: '{extra}' is not in the English file."));
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Every_core_text_the_code_names_exists_in_english_and_finnish()
    {
        var english = Read(CoreResources);
        var finnish = Read(Path.ChangeExtension(CoreResources, null) + ".fi.resx");
        var areas = english.Keys
            .Select(k => k.IndexOf('.', StringComparison.Ordinal) is > 0 and var dot ? k[..dot] : string.Empty)
            .Where(a => a.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in new[] { "LocalMcp.Core", "LocalMcp.Server", "LocalMcp.App" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "src", project), "*.cs", SearchOption.AllDirectories).Where(NotBuildOutput))
            {
                var text = File.ReadAllText(file);

                // CoreText.Message("Area.Name", ...) and the like; in Core also names handed to a helper that looks them up.
                var names = CoreTextName().Matches(text).Select(m => m.Groups["key"].Value)
                    .Concat(project == "LocalMcp.Core"
                        ? QuotedName().Matches(text).Select(m => m.Groups["key"].Value).Where(k => areas.Contains(k[..k.IndexOf('.', StringComparison.Ordinal)]))
                        : []);
                foreach (var name in names.Distinct(StringComparer.Ordinal))
                {
                    used.Add(name);
                    if (!english.ContainsKey(name))
                    {
                        problems.Add($"{Relative(file)}: '{name}' is not in {Relative(CoreResources)}.");
                    }
                    else if (!finnish.TryGetValue(name, out var fi) || string.IsNullOrWhiteSpace(fi))
                    {
                        problems.Add($"{Relative(file)}: '{name}' has no Finnish text.");
                    }
                }
            }
        }

        Assert.True(used.Count > 250, $"Only {used.Count} Core text names were found; the scan is broken.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    }

    [Fact]
    public void Core_english_texts_have_no_finnish_letters()
    {
        var problems = Read(CoreResources)
            .Where(e => e.Value.IndexOfAny(['ä', 'ö', 'å', 'Ä', 'Ö', 'Å']) >= 0)
            .Select(e => $"'{e.Key}' has Finnish letters in the English file: {e.Value}")
            .ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Xaml_has_no_literal_text_outside_the_files_not_yet_translated()
    {
        var pending = File.ReadAllLines(Path.Combine(Root, "tests", "LocalMcp.App.Tests", "Localization", "NotYetTranslated.txt"))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var file in Directory.EnumerateFiles(AppSource, "*.xaml", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            var relative = Relative(file);
            var literals = LiteralText().Matches(File.ReadAllText(file)).Select(m => m.Value).ToList();
            if (pending.Contains(relative))
            {
                if (literals.Count == 0)
                {
                    problems.Add($"{relative} has no literal text left: remove it from NotYetTranslated.txt.");
                }

                continue;
            }

            problems.AddRange(literals.Select(l => $"{relative}: {l} (use {{l:T Area.Name}})"));
        }

        problems.AddRange(pending.Where(p => !File.Exists(Path.Combine(Root, p))).Select(p => $"NotYetTranslated.txt lists {p}, which does not exist."));
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>Keys in <c>{l:T Key}</c>, <c>T.Get("Key")</c> and <c>T.Format("Key", ...)</c> across the app's source.</summary>
    private static IEnumerable<(string Key, string File)> UsedKeys()
    {
        foreach (var file in Directory.EnumerateFiles(AppSource, "*.*", SearchOption.AllDirectories).Where(NotBuildOutput))
        {
            var pattern = Path.GetExtension(file) switch
            {
                ".xaml" => XamlKey(),
                ".cs" => CodeKey(),
                _ => null,
            };
            if (pattern is null || file.EndsWith(Path.Combine("Localization", "T.cs"), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
            {
                yield return (match.Groups["key"].Value, Relative(file));
            }
        }
    }

    private static (Dictionary<string, string>? English, Dictionary<string, string>? Finnish) Resources(string area)
    {
        var english = ResourcePath(area, null);
        var finnish = ResourcePath(area, "fi");
        return (File.Exists(english) ? Read(english) : null, File.Exists(finnish) ? Read(finnish) : null);
    }

    private static string ResourcePath(string area, string? culture)
    {
        var folder = area switch
        {
            "Common" => Path.Combine(AppSource, "Localization"),
            "Shell" => Path.Combine(AppSource, "Shell"),
            "Tray" => Path.Combine(AppSource, "Shell", "Tray"),
            _ => Path.Combine(AppSource, "Features", area),
        };
        return Path.Combine(folder, culture is null ? "Strings.resx" : $"Strings.{culture}.resx");
    }

    private static Dictionary<string, string> Read(string resx) =>
        XDocument.Load(resx).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static HashSet<string> Placeholders(string text) =>
        Placeholder().Matches(text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    private static bool NotBuildOutput(string path) =>
        !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        && !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LocalMcp.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (LocalMcp.slnx) was not found above the test output.");
    }

    [GeneratedRegex(@"\{l:T\s+(?<key>[A-Za-z]+\.[A-Za-z0-9_]+)\s*\}")]
    private static partial Regex XamlKey();

    [GeneratedRegex(@"\bT\.(?:Get|Format)\(\s*""(?<key>[^""]+)""")]
    private static partial Regex CodeKey();

    /// <summary>Attributes that show text, with a literal value that is not a binding or markup extension.</summary>
    [GeneratedRegex(@"\b(?:Text|Content|Header|Title|ToolTip|Watermark)=""(?!\{)[^""]*[A-Za-z][^""]*""")]
    private static partial Regex LiteralText();

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    /// <summary>The name in a <c>CoreText</c> lookup: its first string literal (for <c>Error</c>, the one after the code and the exception).</summary>
    [GeneratedRegex(@"\bCoreText\.(?:Message|Get|Format|Invariant|InCulture|Error)\((?:[^""();]|\([^()]*\))*""(?<key>[A-Za-z]+\.[A-Za-z0-9]+)""")]
    private static partial Regex CoreTextName();

    /// <summary>A quoted <c>Area.Name</c> outside a <c>cref</c>: in Core, a resource name handed to a helper that looks it up.</summary>
    [GeneratedRegex(@"(?<!cref=)""(?<key>[A-Z][A-Za-z]+\.[A-Z][A-Za-z0-9]+)""")]
    private static partial Regex QuotedName();
}
