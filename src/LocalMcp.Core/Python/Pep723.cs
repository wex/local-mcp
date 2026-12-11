using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Python;

/// <summary>
/// Reads the PEP 723 block (<c># /// script</c> ... <c># ///</c>) of a Python script, strictly:
/// only what local-mcp shows the user and lets uv act on is accepted (PLAN 7h).
/// </summary>
/// <remarks>
/// <para>The block is found with the PEP's reference regular expression, on the text after
/// <see cref="NormalizeSource"/>: the same text the runtime writes as <c>main.py</c>, so uv reads
/// exactly the block this class read. There may be at most one; a line reading
/// <c># /// script</c> outside a well-formed block (unclosed, or indented) is refused rather than
/// ignored, so the user never approves a script whose packages uv sees differently.</para>
/// <para>Inside, a subset of TOML: the keys <c>requires-python</c> (a string) and
/// <c>dependencies</c> (an array of strings, on one line or several, with comments and a
/// trailing comma), basic (<c>"..."</c>) and literal (<c>'...'</c>) strings, and comments.
/// Anything else fails with <see cref="ErrorCode.Usage"/>: another key, a dotted key, any table
/// (in particular <c>[tool.uv]</c>, which could change the package index or sources), a
/// multi-line string, an inline table.</para>
/// <para>Each dependency must be a PEP 508 requirement by name: a project name, optional
/// extras, optional version specifiers and an optional environment marker. A direct reference
/// (<c>name @ url</c>, a URL, a path, a VCS link) is refused: packages come from PyPI only.</para>
/// </remarks>
public static partial class Pep723
{
    /// <summary>Most dependencies a block may list.</summary>
    public const int MaxDependencies = 200;

    /// <summary>Longest dependency string accepted.</summary>
    public const int MaxRequirementLength = 1000;

    private const string RequiresPythonKey = "requires-python";
    private const string DependenciesKey = "dependencies";

    /// <summary>
    /// The source as the runtime writes it: without a leading byte-order mark (uv ignores the
    /// block of a file that starts with one) and with <c>\n</c> line ends.
    /// </summary>
    public static string NormalizeSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.StartsWith('﻿'))
        {
            source = source[1..];
        }

        return source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>What the script's block declares; no block means no packages and no Python requirement.</summary>
    public static PythonScriptInfo Parse(string source)
    {
        var text = NormalizeSource(source);
        var blocks = Block().Matches(text).Where(m => m.Groups["type"].Value == "script").ToList();
        if (blocks.Count > 1)
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.TwoBlocks");
        }

        // Every line that looks like an opening must be the opening of the block found.
        var lines = text.Split('\n');
        var openings = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (OpeningLike().IsMatch(lines[i]))
            {
                openings++;
                if (openings > blocks.Count || blocks.Count == 0 || LineOf(text, blocks[0].Index) != i)
                {
                    throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.Malformed", i + 1);
                }
            }
        }

        if (blocks.Count == 0)
        {
            return new PythonScriptInfo([], [], null);
        }

        var content = string.Join(
            '\n',
            blocks[0].Groups["content"].Value.Split('\n')
                .Where(line => line.Length > 0)
                .Select(line => line.Length > 1 ? line[2..] : string.Empty));
        return new BlockReader(content, LineOf(text, blocks[0].Index) + 2).Read();
    }

    /// <summary>
    /// Refuses with <see cref="ErrorCode.Usage"/> when <paramref name="allowed"/> is not empty
    /// and <paramref name="info"/> declares a package not on it (names compared PEP 503 normalised).
    /// </summary>
    public static void CheckAllowed(PythonScriptInfo info, IReadOnlyList<string> allowed)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(allowed);
        if (allowed.Count == 0)
        {
            return;
        }

        var set = allowed.Select(PythonPackageNames.Normalize).ToHashSet(StringComparer.Ordinal);
        var refused = info.PackageNames.Where(n => !set.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
        if (refused.Count > 0)
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.PackageNotAllowed", string.Join(", ", refused));
        }
    }

    /// <summary>The project name of a dependency string, PEP 503 normalised; refuses what is not a PEP 508 requirement by name.</summary>
    public static string RequirementName(string requirement)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        var shown = Shorten(requirement);
        var text = requirement.Trim();
        if (text.Length == 0 || text.Length > MaxRequirementLength)
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.BadRequirement", shown);
        }

        if (LooksLikeReference().IsMatch(text))
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.DirectReference", shown);
        }

        var match = Requirement().Match(text);
        if (!match.Success)
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.BadRequirement", shown);
        }

        var rest = match.Groups["rest"].Value;
        if (rest.StartsWith('@'))
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.DirectReference", shown);
        }

        var semicolon = rest.IndexOf(';', StringComparison.Ordinal);
        var versions = semicolon < 0 ? rest : rest[..semicolon];
        var marker = semicolon < 0 ? null : rest[(semicolon + 1)..];
        if ((match.Groups["extras"].Success && !Extras().IsMatch(match.Groups["extras"].Value))
            || !Versions().IsMatch(versions)
            || (marker is not null && (marker.Trim().Length == 0 || !Marker().IsMatch(marker))))
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.BadRequirement", shown);
        }

        var name = match.Groups["name"].Value;
        if (!PythonPackageNames.IsValid(name))
        {
            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.BadRequirement", shown);
        }

        return PythonPackageNames.Normalize(name);
    }

    private static int LineOf(string text, int index)
    {
        var line = 0;
        for (var i = 0; i < index; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static string Shorten(string value)
    {
        var flat = value.Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length <= 120 ? flat : flat[..120] + "...";
    }

    /// <summary>PEP 723's reference regular expression.</summary>
    [GeneratedRegex(@"^# /// (?<type>[a-zA-Z0-9-]+)$\s(?<content>(^#(| .*)$\s)+)^# ///$", RegexOptions.Multiline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Block();

    /// <summary>A line that a reader might take for the opening of a script block.</summary>
    [GeneratedRegex(@"^\s*#\s*///\s*script\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex OpeningLike();

    [GeneratedRegex(@"^(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)\s*(?<extras>\[[^\]]*\])?\s*(?<rest>.*)\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Requirement();

    [GeneratedRegex(@"^\[\s*([A-Za-z0-9][A-Za-z0-9._-]*\s*(,\s*[A-Za-z0-9][A-Za-z0-9._-]*\s*)*)?\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Extras();

    [GeneratedRegex(@"^\s*(\(\s*)?((~=|===|==|!=|<=|>=|<|>)\s*[A-Za-z0-9_.*+!-]+\s*(,\s*(~=|===|==|!=|<=|>=|<|>)\s*[A-Za-z0-9_.*+!-]+\s*)*)?(\)\s*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Versions();

    [GeneratedRegex(@"^[A-Za-z0-9_.\s'""<>=!~(),*+-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    /// <summary>URLs, paths and VCS links, which PyPI names never look like.</summary>
    [GeneratedRegex(@"(://|^[./\\~]|^[A-Za-z]:[\\/]|^(git|hg|svn|bzr)\+|^file:)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LooksLikeReference();

    [GeneratedRegex(@"^[\s0-9A-Za-z.*,<>=!~+-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PythonSpecifier();

    /// <summary>The TOML subset of the block's content.</summary>
    private sealed class BlockReader(string text, int firstLine)
    {
        private int _pos;
        private string? _requiresPython;
        private List<string>? _dependencies;

        public PythonScriptInfo Read()
        {
            while (true)
            {
                SkipBlankLinesAndComments();
                if (_pos >= text.Length)
                {
                    break;
                }

                if (text[_pos] == '[')
                {
                    var end = text.IndexOf('\n', _pos);
                    var header = (end < 0 ? text[_pos..] : text[_pos..end]).Trim().Trim('[', ']').Trim();
                    var shown = Shorten(header);
                    throw header.StartsWith("tool", StringComparison.OrdinalIgnoreCase)
                        ? CoreText.Error(ErrorCode.Usage, "Python.Pep723.ToolTable", shown)
                        : CoreText.Error(ErrorCode.Usage, "Python.Pep723.Table", shown);
                }

                var key = ReadKey();
                SkipSpaces();
                if (Peek() == '.')
                {
                    throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.UnknownKey", Shorten(key + text[_pos..].Split('=', 2)[0].TrimEnd()));
                }

                Expect('=');
                SkipSpaces();
                switch (key)
                {
                    case RequiresPythonKey:
                        if (_requiresPython is not null)
                        {
                            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.DuplicateKey", key);
                        }

                        _requiresPython = ReadString();
                        if (!PythonSpecifier().IsMatch(_requiresPython) || _requiresPython.Length > 200)
                        {
                            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.BadRequiresPython", Shorten(_requiresPython));
                        }

                        break;

                    case DependenciesKey:
                        if (_dependencies is not null)
                        {
                            throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.DuplicateKey", key);
                        }

                        _dependencies = ReadStringArray();
                        break;

                    default:
                        throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.UnknownKey", Shorten(key));
                }

                EndOfLine();
            }

            var packages = _dependencies ?? [];
            if (packages.Count > MaxDependencies)
            {
                throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.TooManyPackages", MaxDependencies);
            }

            var names = packages.Select(RequirementName).Distinct(StringComparer.Ordinal).ToList();
            return new PythonScriptInfo(packages, names, _requiresPython);
        }

        private char Peek() => _pos < text.Length ? text[_pos] : '\0';

        private LocalMcpException Invalid() =>
            CoreText.Error(ErrorCode.Usage, "Python.Pep723.Invalid", firstLine + LineOf(text, Math.Min(_pos, text.Length)));

        private void SkipSpaces()
        {
            while (_pos < text.Length && text[_pos] is ' ' or '\t')
            {
                _pos++;
            }
        }

        private void SkipComment()
        {
            if (Peek() == '#')
            {
                while (_pos < text.Length && text[_pos] != '\n')
                {
                    _pos++;
                }
            }
        }

        private void SkipBlankLinesAndComments()
        {
            while (true)
            {
                SkipSpaces();
                SkipComment();
                if (Peek() == '\n')
                {
                    _pos++;
                    continue;
                }

                return;
            }
        }

        private void EndOfLine()
        {
            SkipSpaces();
            SkipComment();
            if (_pos < text.Length && text[_pos] != '\n')
            {
                throw Invalid();
            }
        }

        private void Expect(char c)
        {
            if (Peek() != c)
            {
                throw Invalid();
            }

            _pos++;
        }

        private string ReadKey()
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsAsciiLetterOrDigit(text[_pos]) || text[_pos] is '-' or '_'))
            {
                _pos++;
            }

            if (_pos == start)
            {
                // A quoted key, or something that is not a key at all.
                throw Peek() is '"' or '\''
                    ? CoreText.Error(ErrorCode.Usage, "Python.Pep723.UnknownKey", Shorten(text[start..].Split('=', 2)[0].Trim()))
                    : Invalid();
            }

            return text[start.._pos];
        }

        private List<string> ReadStringArray()
        {
            Expect('[');
            var items = new List<string>();
            while (true)
            {
                SkipBlankLinesAndComments();
                if (Peek() == ']')
                {
                    _pos++;
                    return items;
                }

                items.Add(ReadString());
                SkipBlankLinesAndComments();
                if (Peek() == ',')
                {
                    _pos++;
                    continue;
                }

                if (Peek() == ']')
                {
                    _pos++;
                    return items;
                }

                throw Invalid();
            }
        }

        private string ReadString()
        {
            var quote = Peek();
            if (quote is not ('"' or '\''))
            {
                throw Invalid();
            }

            if (_pos + 2 < text.Length && text[_pos + 1] == quote && text[_pos + 2] == quote)
            {
                throw CoreText.Error(ErrorCode.Usage, "Python.Pep723.MultilineString", firstLine + LineOf(text, _pos));
            }

            _pos++;
            var sb = new StringBuilder();
            while (true)
            {
                if (_pos >= text.Length || text[_pos] == '\n')
                {
                    throw Invalid();
                }

                var c = text[_pos++];
                if (c == quote)
                {
                    return sb.ToString();
                }

                if (quote == '"' && c == '\\')
                {
                    sb.Append(ReadEscape());
                }
                else if (char.IsControl(c) && c != '\t')
                {
                    throw Invalid();
                }
                else
                {
                    sb.Append(c);
                }
            }
        }

        private string ReadEscape()
        {
            if (_pos >= text.Length)
            {
                throw Invalid();
            }

            var c = text[_pos++];
            switch (c)
            {
                case 'b': return "\b";
                case 't': return "\t";
                case 'n': return "\n";
                case 'f': return "\f";
                case 'r': return "\r";
                case 'e': return "\u001b";
                case '"': return "\"";
                case '\\': return "\\";
                case 'u' or 'U':
                    var length = c == 'u' ? 4 : 8;
                    if (_pos + length > text.Length
                        || !int.TryParse(text.AsSpan(_pos, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                        || code is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF))
                    {
                        throw Invalid();
                    }

                    _pos += length;
                    return char.ConvertFromUtf32(code);
                default:
                    throw Invalid();
            }
        }
    }
}
