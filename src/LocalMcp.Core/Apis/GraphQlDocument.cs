using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Apis;

/// <summary>An operation in a GraphQL document.</summary>
internal sealed record GraphQlOperation(GraphQlOperationType Type, string? Name);

/// <summary>
/// A small parser for GraphQL's executable-definitions grammar (October 2021 spec, section 2):
/// operations (including the <c>{ ... }</c> shorthand, which is a query), fragments, selection
/// sets, arguments, values, variables, directives, comments, strings and block strings. It
/// checks the whole document's syntax so the operation type it reports is the one a server
/// would run; it does no validation against a schema. Type-system definitions are refused.
/// </summary>
internal static class GraphQlDocument
{
    /// <summary>The longest document accepted.</summary>
    public const int MaxLength = 1024 * 1024;

    /// <summary>The deepest nesting of selection sets, values and types.</summary>
    public const int MaxDepth = 128;

    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>The operation <paramref name="operationName"/> picks, by GraphQL's rules. <see cref="ErrorCode.Usage"/> when it does not parse or is ambiguous.</summary>
    public static GraphQlOperation Select(string? document, string? operationName)
    {
        var operations = Parse(document);
        if (operations.Count == 0)
        {
            throw Usage("The GraphQL document has no operation (only fragments).");
        }

        var named = operations.Where(o => o.Name is not null).GroupBy(o => o.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (named is not null)
        {
            throw Usage($"The GraphQL document has more than one operation named '{named.Key}'.");
        }

        if (operations.Count > 1 && operations.Any(o => o.Name is null))
        {
            throw Usage("The GraphQL document has an anonymous operation next to others; an anonymous operation must be the only one.");
        }

        if (string.IsNullOrEmpty(operationName))
        {
            return operations.Count == 1
                ? operations[0]
                : throw Usage($"The GraphQL document has {operations.Count} operations ({string.Join(", ", operations.Select(o => o.Name))}); give operation_name to choose one.");
        }

        return operations.FirstOrDefault(o => string.Equals(o.Name, operationName, StringComparison.Ordinal))
            ?? throw Usage($"The GraphQL document has no operation named '{ApiUrls.Shorten(operationName, 80)}'.");
    }

    /// <summary>Every operation of the document, in order.</summary>
    public static IReadOnlyList<GraphQlOperation> Parse(string? document)
    {
        if (string.IsNullOrWhiteSpace(document))
        {
            throw Usage("The GraphQL document is empty.");
        }

        if (document.Length > MaxLength)
        {
            throw Usage($"The GraphQL document is longer than {MaxLength} characters.");
        }

        return new Parser(document).Document();
    }

    private static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);

    private enum TokenKind
    {
        End,
        Punctuator,
        Name,
        Int,
        Float,
        String,
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Line, int Column);

    private sealed class Parser
    {
        private readonly string _text;
        private int _position;
        private int _line = 1;
        private int _lineStart;
        private int _depth;
        private Token _token;

        public Parser(string text)
        {
            _text = text;
            _token = Next();
        }

        public List<GraphQlOperation> Document()
        {
            var operations = new List<GraphQlOperation>();
            if (_token.Kind == TokenKind.End)
            {
                throw Fail("the document is empty");
            }

            while (_token.Kind != TokenKind.End)
            {
                if (IsPunctuator("{"))
                {
                    SelectionSet();
                    operations.Add(new GraphQlOperation(GraphQlOperationType.Query, null));
                    continue;
                }

                if (_token.Kind != TokenKind.Name)
                {
                    throw Unexpected();
                }

                switch (_token.Text)
                {
                    case "query":
                    case "mutation":
                    case "subscription":
                        operations.Add(Operation());
                        break;
                    case "fragment":
                        Fragment();
                        break;
                    case "schema" or "scalar" or "type" or "interface" or "union" or "enum" or "input" or "directive" or "extend":
                        throw Fail($"'{_token.Text}' starts a type system definition; only operations and fragments can be sent");
                    default:
                        throw Unexpected();
                }
            }

            return operations;
        }

        private GraphQlOperation Operation()
        {
            var type = _token.Text switch
            {
                "query" => GraphQlOperationType.Query,
                "mutation" => GraphQlOperationType.Mutation,
                _ => GraphQlOperationType.Subscription,
            };
            Advance();
            string? name = null;
            if (_token.Kind == TokenKind.Name)
            {
                name = _token.Text;
                Advance();
            }

            if (IsPunctuator("("))
            {
                VariableDefinitions();
            }

            Directives(constant: false);
            SelectionSet();
            return new GraphQlOperation(type, name);
        }

        private void Fragment()
        {
            Advance();
            if (_token.Kind != TokenKind.Name || _token.Text == "on")
            {
                throw Fail("a fragment needs a name other than 'on'");
            }

            Advance();
            ExpectKeyword("on");
            ExpectName();
            Directives(constant: false);
            SelectionSet();
        }

        private void VariableDefinitions()
        {
            Expect("(");
            do
            {
                Expect("$");
                ExpectName();
                Expect(":");
                Type();
                if (IsPunctuator("="))
                {
                    Advance();
                    Value(constant: true);
                }

                Directives(constant: true);
            }
            while (!IsPunctuator(")"));

            Advance();
        }

        private void Type()
        {
            Enter();
            if (IsPunctuator("["))
            {
                Advance();
                Type();
                Expect("]");
            }
            else
            {
                ExpectName();
            }

            if (IsPunctuator("!"))
            {
                Advance();
            }

            Leave();
        }

        private void Directives(bool constant)
        {
            while (IsPunctuator("@"))
            {
                Advance();
                ExpectName();
                if (IsPunctuator("("))
                {
                    Arguments(constant);
                }
            }
        }

        private void Arguments(bool constant)
        {
            Expect("(");
            do
            {
                ExpectName();
                Expect(":");
                Value(constant);
            }
            while (!IsPunctuator(")"));

            Advance();
        }

        private void SelectionSet()
        {
            Enter();
            Expect("{");
            do
            {
                Selection();
            }
            while (!IsPunctuator("}"));

            Advance();
            Leave();
        }

        private void Selection()
        {
            if (IsPunctuator("..."))
            {
                Advance();
                if (_token.Kind == TokenKind.Name && _token.Text != "on")
                {
                    // Fragment spread.
                    Advance();
                    Directives(constant: false);
                    return;
                }

                // Inline fragment.
                if (_token.Kind == TokenKind.Name)
                {
                    Advance();
                    ExpectName();
                }

                Directives(constant: false);
                SelectionSet();
                return;
            }

            ExpectName();
            if (IsPunctuator(":"))
            {
                Advance();
                ExpectName();
            }

            if (IsPunctuator("("))
            {
                Arguments(constant: false);
            }

            Directives(constant: false);
            if (IsPunctuator("{"))
            {
                SelectionSet();
            }
        }

        private void Value(bool constant)
        {
            Enter();
            switch (_token.Kind)
            {
                case TokenKind.Int:
                case TokenKind.Float:
                case TokenKind.String:
                case TokenKind.Name:
                    Advance();
                    break;
                case TokenKind.Punctuator when _token.Text == "$":
                    if (constant)
                    {
                        throw Fail("a variable cannot be used in a default value");
                    }

                    Advance();
                    ExpectName();
                    break;
                case TokenKind.Punctuator when _token.Text == "[":
                    Advance();
                    while (!IsPunctuator("]"))
                    {
                        Value(constant);
                    }

                    Advance();
                    break;
                case TokenKind.Punctuator when _token.Text == "{":
                    Advance();
                    while (!IsPunctuator("}"))
                    {
                        ExpectName();
                        Expect(":");
                        Value(constant);
                    }

                    Advance();
                    break;
                default:
                    throw Unexpected();
            }

            Leave();
        }

        private void Enter()
        {
            if (++_depth > MaxDepth)
            {
                throw Fail($"it is nested more than {MaxDepth} levels deep");
            }
        }

        private void Leave() => _depth--;

        private bool IsPunctuator(string text) => _token.Kind == TokenKind.Punctuator && _token.Text == text;

        private void Expect(string punctuator)
        {
            if (!IsPunctuator(punctuator))
            {
                throw Fail($"expected '{punctuator}' but found {Describe(_token)}");
            }

            Advance();
        }

        private void ExpectName()
        {
            if (_token.Kind != TokenKind.Name)
            {
                throw Fail($"expected a name but found {Describe(_token)}");
            }

            Advance();
        }

        private void ExpectKeyword(string keyword)
        {
            if (_token.Kind != TokenKind.Name || _token.Text != keyword)
            {
                throw Fail($"expected '{keyword}' but found {Describe(_token)}");
            }

            Advance();
        }

        private void Advance() => _token = Next();

        private LocalMcpException Unexpected() => Fail($"unexpected {Describe(_token)}");

        private LocalMcpException Fail(string reason) =>
            Usage($"The GraphQL document does not parse: {reason} (line {_token.Line}, column {_token.Column}).");

        private static LocalMcpException FailAt(string reason, int line, int column) =>
            Usage($"The GraphQL document does not parse: {reason} (line {line}, column {column}).");

        private static string Describe(Token token) => token.Kind switch
        {
            TokenKind.End => "the end of the document",
            TokenKind.String => "a string",
            _ => $"'{ApiUrls.Shorten(token.Text, 40)}'",
        };

        private Token Next()
        {
            SkipIgnored();
            var line = _line;
            var column = _position - _lineStart + 1;
            if (_position >= _text.Length)
            {
                return new Token(TokenKind.End, string.Empty, line, column);
            }

            var c = _text[_position];
            switch (c)
            {
                case '!' or '$' or '&' or '(' or ')' or ':' or '=' or '@' or '[' or ']' or '{' or '|' or '}':
                    _position++;
                    return new Token(TokenKind.Punctuator, c.ToString(), line, column);
                case '.':
                    if (_position + 2 < _text.Length && _text[_position + 1] == '.' && _text[_position + 2] == '.')
                    {
                        _position += 3;
                        return new Token(TokenKind.Punctuator, "...", line, column);
                    }

                    throw FailAt("a lone '.' (did you mean '...'?)", line, column);
                case '"':
                    return ReadString(line, column);
                default:
                    break;
            }

            if (c == '_' || char.IsAsciiLetter(c))
            {
                var start = _position;
                while (_position < _text.Length && (_text[_position] == '_' || char.IsAsciiLetterOrDigit(_text[_position])))
                {
                    _position++;
                }

                return new Token(TokenKind.Name, _text[start.._position], line, column);
            }

            if (c == '-' || char.IsAsciiDigit(c))
            {
                return ReadNumber(line, column);
            }

            throw FailAt($"an unexpected character '{(char.IsControl(c) ? $"U+{(int)c:X4}" : c.ToString())}'", line, column);
        }

        private void SkipIgnored()
        {
            while (_position < _text.Length)
            {
                var c = _text[_position];
                if (c is ' ' or '\t' or ',' or '﻿')
                {
                    _position++;
                }
                else if (c is '\n' or '\r')
                {
                    NewLine();
                }
                else if (c == '#')
                {
                    while (_position < _text.Length && _text[_position] is not ('\n' or '\r'))
                    {
                        _position++;
                    }
                }
                else
                {
                    return;
                }
            }
        }

        /// <summary>Consumes one line terminator (<c>\r\n</c> counts once) at the current position.</summary>
        private void NewLine()
        {
            if (_text[_position] == '\r' && _position + 1 < _text.Length && _text[_position + 1] == '\n')
            {
                _position++;
            }

            _position++;
            _line++;
            _lineStart = _position;
        }

        private Token ReadNumber(int line, int column)
        {
            var start = _position;
            var isFloat = false;
            if (_text[_position] == '-')
            {
                _position++;
            }

            if (_position >= _text.Length || !char.IsAsciiDigit(_text[_position]))
            {
                throw FailAt("a '-' that does not start a number", line, column);
            }

            if (_text[_position] == '0' && _position + 1 < _text.Length && char.IsAsciiDigit(_text[_position + 1]))
            {
                throw FailAt("a number with a leading zero", line, column);
            }

            SkipDigits();
            if (_position < _text.Length && _text[_position] == '.')
            {
                isFloat = true;
                _position++;
                RequireDigits(line, column);
            }

            if (_position < _text.Length && _text[_position] is 'e' or 'E')
            {
                isFloat = true;
                _position++;
                if (_position < _text.Length && _text[_position] is '+' or '-')
                {
                    _position++;
                }

                RequireDigits(line, column);
            }

            if (_position < _text.Length && (_text[_position] is '.' or '_' || char.IsAsciiLetter(_text[_position])))
            {
                throw FailAt("a number followed directly by a name or '.'", line, column);
            }

            return new Token(isFloat ? TokenKind.Float : TokenKind.Int, _text[start.._position], line, column);
        }

        private void SkipDigits()
        {
            while (_position < _text.Length && char.IsAsciiDigit(_text[_position]))
            {
                _position++;
            }
        }

        private void RequireDigits(int line, int column)
        {
            if (_position >= _text.Length || !char.IsAsciiDigit(_text[_position]))
            {
                throw FailAt("a number without digits after '.' or the exponent", line, column);
            }

            SkipDigits();
        }

        private Token ReadString(int line, int column)
        {
            if (_position + 2 < _text.Length && _text[_position + 1] == '"' && _text[_position + 2] == '"')
            {
                return ReadBlockString(line, column);
            }

            _position++;
            while (true)
            {
                if (_position >= _text.Length)
                {
                    throw FailAt("an unterminated string", line, column);
                }

                var c = _text[_position];
                if (c is '\n' or '\r')
                {
                    throw FailAt("a line break inside a string (use a block string \"\"\"...\"\"\")", line, column);
                }

                if (c == '"')
                {
                    _position++;
                    return new Token(TokenKind.String, string.Empty, line, column);
                }

                if (c == '\\')
                {
                    _position++;
                    if (_position >= _text.Length)
                    {
                        throw FailAt("an unterminated string", line, column);
                    }

                    switch (_text[_position])
                    {
                        case '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't':
                            _position++;
                            break;
                        case 'u':
                            _position++;
                            ReadUnicodeEscape(line, column);
                            break;
                        default:
                            throw FailAt($"an invalid escape '\\{_text[_position]}' in a string", line, column);
                    }

                    continue;
                }

                _position++;
            }
        }

        private void ReadUnicodeEscape(int line, int column)
        {
            if (_position < _text.Length && _text[_position] == '{')
            {
                var close = _text.IndexOf('}', _position);
                var digits = close < 0 ? 0 : close - _position - 1;
                if (close < 0 || digits is < 1 or > 6 || _text.AsSpan(_position + 1, digits).ContainsAnyExcept(HexDigits))
                {
                    throw FailAt("an invalid \\u{...} escape in a string", line, column);
                }

                _position = close + 1;
                return;
            }

            if (_position + 4 > _text.Length || _text.AsSpan(_position, 4).ContainsAnyExcept(HexDigits))
            {
                throw FailAt("an invalid \\u escape in a string", line, column);
            }

            _position += 4;
        }

        private Token ReadBlockString(int line, int column)
        {
            _position += 3;
            while (true)
            {
                if (_position >= _text.Length)
                {
                    throw FailAt("an unterminated block string", line, column);
                }

                var c = _text[_position];
                if (c == '"' && _position + 2 < _text.Length && _text[_position + 1] == '"' && _text[_position + 2] == '"')
                {
                    _position += 3;
                    return new Token(TokenKind.String, string.Empty, line, column);
                }

                if (c == '\\' && _position + 3 < _text.Length && _text[_position + 1] == '"' && _text[_position + 2] == '"' && _text[_position + 3] == '"')
                {
                    _position += 4;
                    continue;
                }

                if (c is '\n' or '\r')
                {
                    NewLine();
                    continue;
                }

                _position++;
            }
        }
    }
}
