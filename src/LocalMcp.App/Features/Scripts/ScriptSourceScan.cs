using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Scripts;

/// <summary>
/// What the review of an imported script shows about its source (PLAN 7e): the profile names
/// it opens and whether it writes. A best-effort text scan, not an analysis: it errs on the
/// side of reporting too much (a name in a comment is listed, any <c>exec</c> word counts as a
/// write), and a name built while the script runs cannot be known, only flagged. In Python
/// (PLAN 7h) a connection is <c>localmcp.open(...)</c>; the built-in <c>open</c> opens files.
/// </summary>
internal sealed partial record ScriptSourceScan(IReadOnlyList<string> OpenedProfiles, bool OpensComputedName, bool CallsExec)
{
    public static ScriptSourceScan Of(string? source, ScriptLanguage language = ScriptLanguage.JavaScript)
    {
        if (string.IsNullOrEmpty(source))
        {
            return new ScriptSourceScan([], false, false);
        }

        var names = new List<string>();
        var computed = false;
        var openCall = language == ScriptLanguage.Python ? PythonOpenCall() : OpenCall();
        foreach (Match call in openCall.Matches(source))
        {
            var literal = LiteralArgument().Match(source, call.Index + call.Length);
            if (literal.Success && literal.Index == call.Index + call.Length && Unescape(literal) is { } name)
            {
                if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
            else
            {
                computed = true;
            }
        }

        return new ScriptSourceScan(names, computed, ExecWord().IsMatch(source));
    }

    /// <summary>The literal's text, or null for a template literal with a <c>${...}</c> part (built at run time).</summary>
    private static string? Unescape(Match literal)
    {
        var quote = literal.Groups["q"].Value;
        var body = literal.Groups["body"].Value;
        if (quote == "`" && body.Contains("${", StringComparison.Ordinal))
        {
            return null;
        }

        return SimpleEscape().Replace(body, m => m.Groups[1].Value);
    }

    /// <summary><c>open(</c> as a call of the host function, not a member such as <c>x.open(</c> or a longer name.</summary>
    [GeneratedRegex(@"(?<![\w$.])open\s*\(\s*", RegexOptions.CultureInvariant)]
    private static partial Regex OpenCall();

    /// <summary><c>localmcp.open(</c>, the Python host module's connection call.</summary>
    [GeneratedRegex(@"(?<![\w.])localmcp\s*\.\s*open\s*\(\s*", RegexOptions.CultureInvariant)]
    private static partial Regex PythonOpenCall();

    /// <summary>A string literal as the whole first argument: followed by <c>)</c> or <c>,</c>.</summary>
    [GeneratedRegex(@"\G(?<q>['""`])(?<body>(?:\\.|(?!\k<q>)[^\\])*)\k<q>\s*[,)]", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex LiteralArgument();

    [GeneratedRegex(@"\\(.)", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex SimpleEscape();

    /// <summary><c>exec</c> as a word: <c>conn.exec(</c>, <c>conn["exec"]</c>, and also a mention in a comment.</summary>
    [GeneratedRegex(@"(?<![\w$])exec(?![\w$])", RegexOptions.CultureInvariant)]
    private static partial Regex ExecWord();
}
