using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace LocalMcp.Core.Apis;

/// <summary>
/// Reads a YAML document (an OpenAPI description, PLAN 7i) into the same <see cref="JsonNode"/>
/// model a JSON document gives, from YamlDotNet's low-level parser events, under caps that keep
/// an untrusted document small: nesting depth <see cref="MaxDepth"/>, at most
/// <see cref="MaxAliases"/> aliases, and at most <see cref="MaxExpandedNodes"/> nodes and
/// <see cref="MaxExpandedChars"/> characters added by expanding them (checked before each
/// expansion, so a "billion laughs" document is refused, never built). The caller caps the
/// document's own size.
/// </summary>
/// <remarks>
/// <para>Scalars follow the YAML 1.2 core schema: plain <c>null</c>, <c>~</c> and the empty value
/// are null; <c>true</c>/<c>false</c> (three spellings) are booleans; decimal, <c>0o</c> octal and
/// <c>0x</c> hex integers and decimal floats are numbers; everything else, including YAML 1.1's
/// <c>yes</c>/<c>no</c>/<c>on</c>/<c>off</c>, dates and <c>.inf</c>/<c>.nan</c> (which JSON cannot hold),
/// stays a string. Quoted and block scalars are always strings. <c>&lt;&lt;</c> is an ordinary key
/// (merge keys are YAML 1.1).</para>
/// <para>Refused, as <see cref="InvalidDataException"/> whose message continues "The OpenAPI
/// document of the API 'x' ...": invalid YAML, more than one document, tags other than the core
/// schema's (<c>!!str</c>, <c>!!int</c>, ... and the non-specific <c>!</c>), mapping keys that are
/// not scalars (collections or aliases), duplicate keys, aliases without an anchor before them,
/// and every cap.</para>
/// </remarks>
internal static class YamlJson
{
    /// <summary>The deepest nesting of mappings and sequences.</summary>
    public const int MaxDepth = 64;

    /// <summary>The most aliases (<c>*name</c>) a document may use.</summary>
    public const int MaxAliases = 100;

    /// <summary>The most nodes (keys included) that expanding aliases may add.</summary>
    public const int MaxExpandedNodes = 100_000;

    /// <summary>The most characters of keys and scalars that expanding aliases may add.</summary>
    public const long MaxExpandedChars = ApiClient.MaxDescriptionBytes;

    private const string CoreTag = "tag:yaml.org,2002:";

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    private static readonly System.Buffers.SearchValues<char> OctalDigits = System.Buffers.SearchValues.Create("01234567");

    /// <summary>The document as a JSON node (null for a document that is only a null).</summary>
    public static JsonNode? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new Builder();
        var documents = 0;
        var parser = new Parser(new StringReader(text));
        while (Next(parser))
        {
            switch (parser.Current)
            {
                case DocumentStart:
                    if (++documents > 1)
                    {
                        throw Refuse("has more than one YAML document; local-mcp reads a single document");
                    }

                    break;
                case Scalar scalar:
                    builder.Scalar(scalar);
                    break;
                case MappingStart mapping:
                    builder.Start(mapping, new JsonObject(), CoreTag + "map");
                    break;
                case SequenceStart sequence:
                    builder.Start(sequence, new JsonArray(), CoreTag + "seq");
                    break;
                case MappingEnd or SequenceEnd:
                    builder.End();
                    break;
                case AnchorAlias alias:
                    builder.Alias(alias);
                    break;
                default:
                    break;
            }
        }

        if (documents == 0)
        {
            throw Refuse("is empty");
        }

        return builder.Root;
    }

    /// <summary>The node as UTF-8 JSON.</summary>
    public static byte[] ToUtf8(JsonNode? node)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = MaxDepth + 1 }))
        {
            if (node is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                node.WriteTo(writer);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>The parser's next event; a syntax error is a refusal.</summary>
    private static bool Next(Parser parser)
    {
        try
        {
            return parser.MoveNext();
        }
        catch (YamlException e)
        {
            throw Refuse(string.Create(CultureInfo.InvariantCulture, $"is not valid YAML (line {e.Start.Line}, column {e.Start.Column}): {Reason(e)}"), e);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IndexOutOfRangeException or FormatException or OverflowException)
        {
            // YamlDotNet's scanner fails this way on some malformed input (found by the mangled-documents test).
            throw Refuse("is not valid YAML", e);
        }
    }

    private static InvalidDataException Refuse(string message, Exception? inner = null) => new(message + ".", inner);

    private static string At(Mark mark) => string.Create(CultureInfo.InvariantCulture, $"line {mark.Line}");

    /// <summary>YamlDotNet's message without the positions it starts with.</summary>
    private static string Reason(YamlException e)
    {
        var message = e.Message;
        if (message.StartsWith("(Line:", StringComparison.Ordinal) && message.IndexOf("): ", StringComparison.Ordinal) is var colon and >= 0)
        {
            message = message[(colon + 3)..];
        }

        return ApiUrls.Shorten(message.Trim().TrimEnd('.'), 200);
    }

    private static string Quote(string text) => ApiUrls.Shorten(text, 60);

    private static string? TagOf(NodeEvent e) => e.Tag.IsEmpty ? null : e.Tag.Value;

    /// <summary>A node with its size, for the caps: nodes and characters it holds, and how many collection levels deep it goes.</summary>
    private sealed record Anchored(JsonNode? Node, long Nodes, long Chars, int Height);

    private sealed class Frame(JsonNode node, string? anchor)
    {
        public JsonNode Node { get; } = node;

        public string? Anchor { get; } = anchor;

        /// <summary>The key whose value comes next; null when a mapping waits for a key.</summary>
        public string? Key { get; set; }

        public long Nodes { get; set; } = 1;

        public long Chars { get; set; }

        public int Height { get; set; } = 1;

        public bool WaitsForKey => Node is JsonObject && Key is null;
    }

    private sealed class Builder
    {
        private readonly List<Frame> _stack = [];
        private readonly Dictionary<string, Anchored> _anchors = new(StringComparer.Ordinal);
        private int _aliases;
        private long _expandedNodes;
        private long _expandedChars;

        public JsonNode? Root { get; private set; }

        public void Start(NodeEvent e, JsonNode node, string ownTag)
        {
            RefuseKey(e.Start);
            if (TagOf(e) is { } tag && tag != "!" && tag != ownTag)
            {
                throw CustomTag(tag, e.Start);
            }

            if (_stack.Count + 1 > MaxDepth)
            {
                throw TooDeep(e.Start);
            }

            _stack.Add(new Frame(node, e.Anchor.IsEmpty ? null : e.Anchor.Value));
        }

        public void End()
        {
            var frame = _stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            var done = new Anchored(frame.Node, frame.Nodes, frame.Chars, frame.Height);
            if (frame.Anchor is not null)
            {
                _anchors[frame.Anchor] = done;
            }

            Add(done);
        }

        public void Scalar(Scalar e)
        {
            if (_stack.Count > 0 && _stack[^1].WaitsForKey)
            {
                var frame = _stack[^1];
                if (TagOf(e) is { } tag && tag is not ("!" or "?" or CoreTag + "str" or CoreTag + "int" or CoreTag + "float" or CoreTag + "bool" or CoreTag + "null"))
                {
                    throw CustomTag(tag, e.Start);
                }

                // A key is its text, as JSON writes it: 200 and "200" are the same key.
                var key = e.Value;
                if (((JsonObject)frame.Node).ContainsKey(key))
                {
                    throw Refuse($"has the key '{Quote(key)}' twice in one mapping ({At(e.Start)})");
                }

                frame.Key = key;
                frame.Nodes++;
                frame.Chars += key.Length;
                if (!e.Anchor.IsEmpty)
                {
                    _anchors[e.Anchor.Value] = new Anchored(JsonValue.Create(key), 1, key.Length, 0);
                }

                return;
            }

            var value = new Anchored(Resolve(e), 1, e.Value.Length, 0);
            if (!e.Anchor.IsEmpty)
            {
                _anchors[e.Anchor.Value] = value;
            }

            Add(value);
        }

        public void Alias(AnchorAlias e)
        {
            RefuseKey(e.Start);
            if (++_aliases > MaxAliases)
            {
                throw Refuse(string.Create(CultureInfo.InvariantCulture, $"uses more than {MaxAliases} YAML aliases, which is local-mcp's limit"));
            }

            if (!_anchors.TryGetValue(e.Value.Value, out var anchored))
            {
                throw Refuse($"uses the alias '*{Quote(e.Value.Value)}' ({At(e.Start)}) without an anchor before it");
            }

            if (_expandedNodes + anchored.Nodes > MaxExpandedNodes)
            {
                throw Refuse(string.Create(CultureInfo.InvariantCulture, $"would grow by more than {MaxExpandedNodes:N0} nodes once its YAML aliases are expanded, which is local-mcp's limit"));
            }

            if (_expandedChars + anchored.Chars > MaxExpandedChars)
            {
                throw Refuse(string.Create(CultureInfo.InvariantCulture, $"would grow by more than {MaxExpandedChars / (1024 * 1024)} MiB of text once its YAML aliases are expanded, which is local-mcp's limit"));
            }

            if (_stack.Count + anchored.Height > MaxDepth)
            {
                throw TooDeep(e.Start);
            }

            _expandedNodes += anchored.Nodes;
            _expandedChars += anchored.Chars;
            Add(anchored with { Node = anchored.Node?.DeepClone() });
        }

        private void Add(Anchored node)
        {
            if (_stack.Count == 0)
            {
                Root = node.Node;
                return;
            }

            var parent = _stack[^1];
            parent.Nodes += node.Nodes;
            parent.Chars += node.Chars;
            parent.Height = Math.Max(parent.Height, node.Height + 1);
            if (parent.Node is JsonObject mapping)
            {
                mapping[parent.Key!] = node.Node;
                parent.Key = null;
            }
            else
            {
                ((JsonArray)parent.Node).Add(node.Node);
            }
        }

        /// <summary>Refuses a collection or an alias where a mapping waits for its key.</summary>
        private void RefuseKey(Mark at)
        {
            if (_stack.Count > 0 && _stack[^1].WaitsForKey)
            {
                throw Refuse($"has a mapping key that is not a plain or quoted scalar ({At(at)}); local-mcp reads only scalar keys");
            }
        }

        private static InvalidDataException TooDeep(Mark at) =>
            Refuse(string.Create(CultureInfo.InvariantCulture, $"is nested more than {MaxDepth} levels deep ({At(at)}), which is local-mcp's limit for YAML"));

        private static InvalidDataException CustomTag(string tag, Mark at) =>
            Refuse($"uses the YAML tag '{Quote(tag)}' ({At(at)}); local-mcp reads YAML without custom tags");
    }

    /// <summary>A scalar's value: by its tag when it has a core one, by the core schema when it is plain, else a string.</summary>
    private static JsonNode? Resolve(Scalar e)
    {
        var tag = TagOf(e);
        var text = e.Value;
        switch (tag)
        {
            case null or "?":
                return e.Style is ScalarStyle.Plain or ScalarStyle.Any ? Core(text).Node : JsonValue.Create(text);
            case "!" or CoreTag + "str":
                return JsonValue.Create(text);
            case CoreTag + "null" or CoreTag + "bool" or CoreTag + "int" or CoreTag + "float":
                var (node, kind) = Core(text);

                // An integer is a float too (!!float 1 is 1.0).
                if (CoreTag + kind != tag && !(kind == "int" && tag == CoreTag + "float"))
                {
                    throw Refuse($"has the value '{Quote(text)}' tagged '{tag}' ({At(e.Start)}), which it is not");
                }

                return node;
            default:
                throw Refuse($"uses the YAML tag '{Quote(tag)}' ({At(e.Start)}); local-mcp reads YAML without custom tags");
        }
    }

    /// <summary>The YAML 1.2 core schema's reading of a plain scalar, and the name of its type.</summary>
    internal static (JsonNode? Node, string Kind) Core(string text)
    {
        switch (text)
        {
            case "" or "~" or "null" or "Null" or "NULL":
                return (null, "null");
            case "true" or "True" or "TRUE":
                return (JsonValue.Create(true), "bool");
            case "false" or "False" or "FALSE":
                return (JsonValue.Create(false), "bool");
            default:
                break;
        }

        if (IsDecimalInteger(text))
        {
            return (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var small)
                ? JsonValue.Create(small)
                : Number(StripZeros(text)), "int");
        }

        if (text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'o'))
        {
            var hex = text[1] == 'x';
            var digits = text.AsSpan(2);
            if (digits.ContainsAnyExcept(hex ? HexDigits : OctalDigits))
            {
                return (JsonValue.Create(text), "str");
            }

            // Beyond 64 bits the value stays a string: JSON has no hex, and no API description needs one.
            return TryRadix(digits, hex ? 16 : 8, out var value) ? (JsonValue.Create(value), "int") : (JsonValue.Create(text), "str");
        }

        if (FloatText(text) is { } json)
        {
            return (Number(json), "float");
        }

        // .inf, -.inf and .nan are floats in YAML, but JSON has no such numbers: they stay strings.
        return (JsonValue.Create(text), "str");
    }

    private static JsonNode Number(string json) => JsonNode.Parse(json)!;

    private static bool IsDecimalInteger(string text)
    {
        var digits = text.AsSpan(text.Length > 0 && text[0] is '-' or '+' ? 1 : 0);
        return digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>A decimal integer as JSON writes it: no '+', no leading zeros.</summary>
    private static string StripZeros(string text)
    {
        var negative = text[0] == '-';
        var digits = text.AsSpan(text[0] is '-' or '+' ? 1 : 0).TrimStart('0');
        return digits.IsEmpty ? "0" : (negative ? "-" : string.Empty) + digits.ToString();
    }

    private static bool TryRadix(ReadOnlySpan<char> digits, int radix, out ulong value)
    {
        value = 0;
        foreach (var c in digits)
        {
            var digit = (ulong)(c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10);
            if (value > (ulong.MaxValue - digit) / (ulong)radix)
            {
                return false;
            }

            value = (value * (ulong)radix) + digit;
        }

        return true;
    }

    /// <summary>
    /// A core-schema float (<c>[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?</c>) as a JSON
    /// number, or null when <paramref name="text"/> is not one.
    /// </summary>
    private static string? FloatText(string text)
    {
        var span = text.AsSpan();
        var negative = false;
        if (span.Length > 0 && span[0] is '-' or '+')
        {
            negative = span[0] == '-';
            span = span[1..];
        }

        var exponentAt = span.IndexOfAny('e', 'E');
        var mantissa = exponentAt < 0 ? span : span[..exponentAt];
        var exponent = exponentAt < 0 ? ReadOnlySpan<char>.Empty : span[(exponentAt + 1)..];
        var dot = mantissa.IndexOf('.');
        var whole = dot < 0 ? mantissa : mantissa[..dot];
        var fraction = dot < 0 ? ReadOnlySpan<char>.Empty : mantissa[(dot + 1)..];
        if ((whole.IsEmpty && fraction.IsEmpty) || whole.ContainsAnyExceptInRange('0', '9') || fraction.ContainsAnyExceptInRange('0', '9'))
        {
            return null;
        }

        if (exponentAt >= 0)
        {
            var exponentDigits = exponent.Length > 0 && exponent[0] is '-' or '+' ? exponent[1..] : exponent;
            if (exponentDigits.IsEmpty || exponentDigits.ContainsAnyExceptInRange('0', '9'))
            {
                return null;
            }
        }

        var trimmed = whole.TrimStart('0');
        return string.Concat(
            negative ? "-" : string.Empty,
            trimmed.IsEmpty ? "0" : trimmed,
            fraction.IsEmpty ? string.Empty : "." + fraction.ToString(),
            exponentAt < 0 ? string.Empty : "e" + exponent.ToString());
    }
}
