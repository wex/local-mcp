using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Sql;

/// <summary>Something <see cref="StatementBodyTracker"/> rejects: where it is and what to tell the agent.</summary>
internal readonly record struct BodyProblem(int Index, string Message);

/// <summary>
/// Decides whether a <c>;</c> ends the statement or belongs to the body of a routine or trigger
/// (SPEC 5). A lexer feeds it the tokens of the text in order, without whitespace and comments;
/// the SQL lexer (<see cref="SqlPreparer"/>) and the MySQL driver's last check
/// (<c>MySqlStatementScanner</c>) both use it, so they apply the same rule.
/// </summary>
/// <remarks>
/// <para>Bodies are tracked only in these statements; in any other statement a <c>;</c> followed
/// by more SQL is still a second statement:</para>
/// <list type="bullet">
/// <item>SQLite: <c>CREATE [TEMP|TEMPORARY] TRIGGER ... BEGIN ... END</c>. The body opens at the
/// first <c>BEGIN</c> outside parentheses; inside it <c>CASE ... END</c> nests.</item>
/// <item>PostgreSQL: <c>CREATE [OR REPLACE] FUNCTION|PROCEDURE name(...) ... BEGIN ATOMIC ... END</c>,
/// with <c>BEGIN ATOMIC</c> after the parameter list and before any <c>AS</c> or <c>RETURN</c>;
/// inside it <c>CASE ... END</c> nests. <c>$$</c> bodies need nothing: the lexer reads them as
/// strings.</item>
/// <item>MySQL and MariaDB: <c>CREATE [OR REPLACE] [DEFINER = user] [AGGREGATE]
/// PROCEDURE|FUNCTION|TRIGGER|EVENT</c>. The header is read far enough to find where the body
/// starts (after the parameter list and characteristics, after <c>RETURNS type</c>, after
/// <c>FOR EACH ROW [FOLLOWS|PRECEDES name]</c>, after <c>ON SCHEDULE ... DO</c>). If the body
/// starts with a compound statement (optionally labelled), its blocks are tracked:
/// <c>BEGIN ... END</c>, <c>IF ... END IF</c>, <c>CASE ... END CASE</c>, <c>LOOP ... END
/// LOOP</c>, <c>WHILE ... DO ... END WHILE</c>, <c>REPEAT ... END REPEAT</c> and MariaDB's
/// <c>FOR ... DO ... END FOR</c>, each only where a statement starts (after <c>BEGIN</c>,
/// <c>;</c>, a label, <c>THEN</c>/<c>ELSE</c> of an IF or CASE statement, <c>DO</c>,
/// <c>LOOP</c>, <c>REPEAT</c>, or the condition list of <c>DECLARE ... HANDLER FOR</c>), so
/// the <c>IF()</c> and <c>REPEAT()</c> functions do not count. A <c>CASE</c> expression
/// anywhere nests until its <c>END</c>.</item>
/// </list>
/// <para>The body ends with the <c>END</c> that closes its outermost block; after it only that
/// END's keyword or label and one trailing <c>;</c> may follow. A body that is never closed, or an
/// END IF/LOOP/... written as a bare END, is rejected.</para>
/// <para>Safety rests on erring in one direction. The danger is the tracker believing a
/// <c>;</c> is inside a body while the server has already ended the statement and runs the
/// rest as a second one. So a keyword opens a block only where the server certainly reads it as
/// one (not after a <c>.</c>, not in expression position), while <c>END</c> closes a block
/// wherever it may be the keyword: only a word written directly after <c>name.</c> or
/// <c>`name`.</c> is taken for a name. Getting it wrong in that direction closes the body early
/// and the statement is rejected, never split. Keywords inside strings, quoted identifiers and
/// comments never reach the tracker.</para>
/// </remarks>
internal sealed class StatementBodyTracker
{
    private static readonly HashSet<string> TypeWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRECISION", "VARYING", "UNSIGNED", "SIGNED", "ZEROFILL", "BINARY", "ASCII", "UNICODE", "BYTE",
        "CHAR", "VARCHAR", "VARBINARY", "NATIONAL",
    };

    private static readonly HashSet<string> CharacteristicWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "NOT", "DETERMINISTIC", "CONTAINS", "NO", "READS", "MODIFIES", "SQL", "DATA", "SECURITY", "DEFINER", "INVOKER",
    };

    /// <summary>MySQL words that shape blocks; never a label and never the start of a plain statement.</summary>
    private static readonly HashSet<string> StructureWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "BEGIN", "END", "IF", "CASE", "LOOP", "WHILE", "REPEAT", "FOR", "ELSE", "ELSEIF", "WHEN", "THEN", "UNTIL", "DO", "DECLARE",
    };

    private readonly string _sql;
    private readonly SqlDialect _dialect;
    private readonly Func<int, string> _location;
    private readonly List<Frame> _frames = [];

    private Phase _phase = Phase.Start;
    private RoutineKind _kind;
    private int _parens;
    private bool _typeCharacter;

    private Token _token;
    private Token _previous;
    private Token _beforePrevious;
    private bool _semicolonInside;

    // MySQL bodies.
    private bool _atStart;
    private bool _pendingLabel;
    private BeginSuffix _beginSuffix;
    private Frame? _closed;
    private bool _labelAllowed;
    private bool _labelled;
    private HandlerState _handler;
    private int _closedAt = -1;

    /// <param name="sql">The text the token positions refer to.</param>
    /// <param name="dialect">Which statements have bodies, and how.</param>
    /// <param name="location">Describes a position in <paramref name="sql"/> for messages.</param>
    public StatementBodyTracker(string sql, SqlDialect dialect, Func<int, string> location)
    {
        _sql = sql;
        _dialect = dialect;
        _location = location;
    }

    private enum Phase
    {
        Start,
        Create,
        Definer,
        Name,
        Parameters,
        Returns,
        ReturnsType,
        TypeTail,
        TypeArguments,
        TypeName,
        Characteristics,
        CharacteristicValue,
        TriggerFor,
        TriggerEach,
        TriggerRow,
        TriggerOrder,
        TriggerOrderName,
        EventSchedule,
        EventDo,
        SqliteHeader,
        PostgresHeader,
        PostgresBegin,
        BodyNext,
        Body,
        Closed,
        Inert,
        Failed,
    }

    private enum RoutineKind
    {
        None,
        Procedure,
        Function,
        Trigger,
        Event,
    }

    private enum TokenKind
    {
        None,
        Word,
        Quoted,
        Other,
        Punctuation,
    }

    private enum FrameKind
    {
        Block,
        If,
        CaseStatement,
        CaseExpression,
        Loop,
        While,
        Repeat,
        For,
    }

    private enum BeginSuffix
    {
        None,
        AfterBegin,
        AfterNot,
    }

    private enum HandlerState
    {
        None,
        Declare,
        Kind,
        Handler,
        Condition,
        SqlState,
        NotFound,
        AfterCondition,
    }

    /// <summary>True once the statement was seen to start with CREATE (used for hints in messages).</summary>
    public bool StartsWithCreate { get; private set; }

    /// <summary>The first problem found; after one the tracker ignores everything.</summary>
    public BodyProblem? Problem { get; private set; }

    /// <summary>A keyword, identifier or number.</summary>
    public void Word(int start, int end) => Feed(TokenKind.Word, start, end);

    /// <summary>A string literal or quoted identifier, quotes included.</summary>
    public void Quoted(int start, int end) => Feed(TokenKind.Quoted, start, end);

    /// <summary>A token that is never a keyword: a placeholder or a variable such as <c>@x</c>.</summary>
    public void Other(int start, int end) => Feed(TokenKind.Other, start, end);

    /// <summary>Any other single character (operators, parentheses, <c>.</c>, <c>,</c>, <c>:</c>).</summary>
    public void Punctuation(int index) => Feed(TokenKind.Punctuation, index, index + 1);

    /// <summary>A <c>;</c>. Returns true when it is inside a body, false when it ends the statement.</summary>
    public bool Semicolon(int index)
    {
        _semicolonInside = false;
        Feed(TokenKind.Punctuation, index, index + 1);
        return _semicolonInside && Problem is null;
    }

    /// <summary>Call at the end of the text (or at the <c>;</c> that ends the statement): reports a body that is not closed.</summary>
    public BodyProblem? Finish()
    {
        if (Problem is not null)
        {
            return Problem;
        }

        if (_phase is Phase.Body or Phase.Closed)
        {
            CheckPendingSuffix();
        }

        if (Problem is null && _phase == Phase.Body && _frames.Count > 0)
        {
            var open = _frames[^1];
            Fail(open.Index, $"The routine body is not closed: the {Describe(open)} at {_location(open.Index)} has no matching {Closer(open.Kind)}. " +
                "Add the missing END, or quote END where it is a name.");
        }

        return Problem;
    }

    private void Feed(TokenKind kind, int start, int end)
    {
        if (_phase is Phase.Inert or Phase.Failed)
        {
            return;
        }

        _token = new Token(kind, start, end);
        while (Step())
        {
            if (_phase is Phase.Inert or Phase.Failed)
            {
                break;
            }
        }

        _beforePrevious = _previous;
        _previous = _token;
    }

    /// <summary>Handles the current token in the current phase; true means handle it again in the new phase.</summary>
    private bool Step()
    {
        if (IsPunctuation(';') && _phase is not (Phase.Body or Phase.Closed))
        {
            // The statement ends before any body opened: nothing to track.
            _phase = Phase.Inert;
            return false;
        }

        switch (_phase)
        {
            case Phase.Start:
                StartsWithCreate = IsKeyword("CREATE");
                _phase = StartsWithCreate ? Phase.Create : Phase.Inert;
                return false;

            case Phase.Create:
                return Create();

            case Phase.Definer:
                // DEFINER = user: skip the user (name, @host, CURRENT_USER()) up to the next keyword.
                if (IsKeyword("AGGREGATE") || IsKindWord())
                {
                    _phase = Phase.Create;
                    return true;
                }

                return false;

            case Phase.Name:
                if (IsPunctuation('('))
                {
                    _parens = 1;
                    _phase = Phase.Parameters;
                }
                else if (_token.Kind is not (TokenKind.Word or TokenKind.Quoted) && !IsPunctuation('.'))
                {
                    _phase = Phase.Inert;
                }

                return false;

            case Phase.Parameters:
                if (Parentheses() == 0)
                {
                    _phase = _dialect == SqlDialect.PostgreSql ? Phase.PostgresHeader
                        : _kind == RoutineKind.Function ? Phase.Returns
                        : Phase.Characteristics;
                }

                return false;

            case Phase.Returns:
                _phase = IsKeyword("RETURNS") ? Phase.ReturnsType : Phase.Inert;
                return false;

            case Phase.ReturnsType:
                _typeCharacter = false;
                _phase = _token.Kind == TokenKind.Word ? Phase.TypeTail : Phase.Inert;
                return false;

            case Phase.TypeTail:
                return TypeTail();

            case Phase.TypeArguments:
                if (Parentheses() == 0)
                {
                    _phase = Phase.TypeTail;
                }

                return false;

            case Phase.TypeName:
                if (_token.Kind is TokenKind.Word or TokenKind.Quoted)
                {
                    _phase = Phase.TypeTail;
                    return false;
                }

                _phase = Phase.Characteristics;
                return true;

            case Phase.Characteristics:
                if (IsKeyword("COMMENT") || IsKeyword("LANGUAGE"))
                {
                    _phase = Phase.CharacteristicValue;
                    return false;
                }

                if (_token.Kind == TokenKind.Word && CharacteristicWords.Contains(Text()))
                {
                    return false;
                }

                return StartBody();

            case Phase.CharacteristicValue:
                _phase = Phase.Characteristics;
                return false;

            case Phase.TriggerFor:
                if (Parentheses() == 0 && IsKeyword("FOR"))
                {
                    _phase = Phase.TriggerEach;
                }

                return false;

            case Phase.TriggerEach:
                _phase = IsKeyword("EACH") ? Phase.TriggerRow : Phase.Inert;
                return false;

            case Phase.TriggerRow:
                _phase = IsKeyword("ROW") ? Phase.TriggerOrder : Phase.Inert;
                return false;

            case Phase.TriggerOrder:
                if (IsKeyword("FOLLOWS") || IsKeyword("PRECEDES"))
                {
                    _phase = Phase.TriggerOrderName;
                    return false;
                }

                return StartBody();

            case Phase.TriggerOrderName:
                _phase = _token.Kind is TokenKind.Word or TokenKind.Quoted ? Phase.BodyNext : Phase.Inert;
                return false;

            case Phase.EventSchedule:
                if (IsKeyword("SCHEDULE"))
                {
                    _phase = Phase.EventDo;
                }

                return false;

            case Phase.EventDo:
                if (Parentheses() == 0 && IsKeyword("DO"))
                {
                    _phase = Phase.BodyNext;
                }

                return false;

            case Phase.BodyNext:
                return StartBody();

            case Phase.SqliteHeader:
                if (Parentheses() == 0 && IsKeyword("BEGIN"))
                {
                    Push(FrameKind.Block);
                    _phase = Phase.Body;
                }

                return false;

            case Phase.PostgresHeader:
                if (Parentheses() == 0)
                {
                    if (IsKeyword("AS") || IsKeyword("RETURN"))
                    {
                        _phase = Phase.Inert;
                    }
                    else if (IsKeyword("BEGIN"))
                    {
                        _phase = Phase.PostgresBegin;
                    }
                }

                return false;

            case Phase.PostgresBegin:
                if (IsKeyword("ATOMIC"))
                {
                    Push(FrameKind.Block, _previous.Start);
                    _phase = Phase.Body;
                    return false;
                }

                _phase = Phase.PostgresHeader;
                return true;

            case Phase.Body:
                return _dialect == SqlDialect.MySql ? MySqlBody() : SimpleBody();

            case Phase.Closed:
                return Closed();

            default:
                return false;
        }
    }

    private bool Create()
    {
        if (IsKeyword("OR") || IsKeyword("REPLACE"))
        {
            return false;
        }

        if (_dialect == SqlDialect.Sqlite && (IsKeyword("TEMP") || IsKeyword("TEMPORARY")))
        {
            return false;
        }

        if (_dialect == SqlDialect.MySql && IsKeyword("DEFINER"))
        {
            _phase = Phase.Definer;
            return false;
        }

        if (_dialect == SqlDialect.MySql && IsKeyword("AGGREGATE"))
        {
            return false;
        }

        _kind = !IsKindWord() ? RoutineKind.None
            : IsKeyword("PROCEDURE") ? RoutineKind.Procedure
            : IsKeyword("FUNCTION") ? RoutineKind.Function
            : IsKeyword("TRIGGER") ? RoutineKind.Trigger
            : RoutineKind.Event;

        _phase = (_dialect, _kind) switch
        {
            (SqlDialect.Sqlite, RoutineKind.Trigger) => Phase.SqliteHeader,
            (SqlDialect.PostgreSql, RoutineKind.Procedure or RoutineKind.Function) => Phase.Name,
            (SqlDialect.MySql, RoutineKind.Procedure or RoutineKind.Function) => Phase.Name,
            (SqlDialect.MySql, RoutineKind.Trigger) => Phase.TriggerFor,
            (SqlDialect.MySql, RoutineKind.Event) => Phase.EventSchedule,
            _ => Phase.Inert,
        };

        return false;
    }

    private bool IsKindWord() =>
        IsKeyword("PROCEDURE") || IsKeyword("FUNCTION") || IsKeyword("TRIGGER") || IsKeyword("EVENT");

    /// <summary>The type after RETURNS: a name, arguments in parentheses, and attributes.</summary>
    private bool TypeTail()
    {
        if (IsPunctuation('('))
        {
            _parens = 1;
            _typeCharacter = false;
            _phase = Phase.TypeArguments;
            return false;
        }

        if (_token.Kind == TokenKind.Word)
        {
            if (IsKeyword("CHARACTER"))
            {
                _typeCharacter = true;
                return false;
            }

            if ((IsKeyword("SET") && _typeCharacter) || IsKeyword("CHARSET") || IsKeyword("COLLATE"))
            {
                _typeCharacter = false;
                _phase = Phase.TypeName;
                return false;
            }

            if (TypeWords.Contains(Text()))
            {
                _typeCharacter = false;
                return false;
            }
        }

        _typeCharacter = false;
        _phase = Phase.Characteristics;
        return true;
    }

    /// <summary>The current token is the first of a MySQL routine body.</summary>
    private bool StartBody()
    {
        _phase = Phase.Body;
        _atStart = true;
        return true;
    }

    /// <summary>A body tracked only for CASE ... END (SQLite triggers, PostgreSQL BEGIN ATOMIC).</summary>
    private bool SimpleBody()
    {
        if (IsPunctuation(';'))
        {
            _semicolonInside = true;
        }
        else if (IsEnd())
        {
            Pop();
        }
        else if (IsKeyword("CASE"))
        {
            Push(FrameKind.CaseExpression);
        }

        return false;
    }

    private bool MySqlBody()
    {
        if (_closed is not null || _labelAllowed)
        {
            if (!AfterEnd())
            {
                return false;
            }
        }

        if (_pendingLabel)
        {
            _pendingLabel = false;
            if (IsPunctuation(':'))
            {
                _atStart = true;
                _labelled = true;
                return false;
            }

            if (_frames.Count == 0)
            {
                // The routine body is one plain statement: it cannot contain ';'.
                _phase = Phase.Inert;
                return false;
            }
        }

        if (IsPunctuation(';'))
        {
            if (_frames.Count == 0)
            {
                _phase = Phase.Inert;
                return false;
            }

            _semicolonInside = true;
            _atStart = true;
            _beginSuffix = BeginSuffix.None;
            _handler = HandlerState.None;
            return false;
        }

        if (_handler != HandlerState.None)
        {
            return Handler();
        }

        if (_atStart)
        {
            return StatementStart();
        }

        if (_token.Kind != TokenKind.Word)
        {
            return false;
        }

        if (IsEnd())
        {
            Pop();
            return false;
        }

        var top = _frames.Count > 0 ? _frames[^1] : (Frame?)null;
        if (IsKeyword("CASE"))
        {
            Push(FrameKind.CaseExpression);
        }
        else if ((IsKeyword("THEN") || IsKeyword("ELSE")) && top?.Kind is FrameKind.If or FrameKind.CaseStatement)
        {
            _atStart = true;
        }
        else if (IsKeyword("DO") && top is { Kind: FrameKind.While or FrameKind.For, AwaitDo: true })
        {
            _frames[^1] = top.Value with { AwaitDo = false };
            _atStart = true;
        }

        return false;
    }

    /// <summary>A token where a MySQL statement starts.</summary>
    private bool StatementStart()
    {
        _atStart = false;
        var labelled = _labelled;
        _labelled = false;

        // MariaDB: BEGIN NOT ATOMIC.
        if (_beginSuffix == BeginSuffix.AfterBegin && IsKeyword("NOT"))
        {
            _beginSuffix = BeginSuffix.AfterNot;
            _atStart = true;
            return false;
        }

        if (_beginSuffix == BeginSuffix.AfterNot && IsKeyword("ATOMIC"))
        {
            _beginSuffix = BeginSuffix.None;
            _atStart = true;
            return false;
        }

        _beginSuffix = BeginSuffix.None;

        if (_token.Kind == TokenKind.Word && !AfterDot())
        {
            if (IsKeyword("BEGIN"))
            {
                Push(FrameKind.Block, labelled: labelled);
                _atStart = true;
                _beginSuffix = BeginSuffix.AfterBegin;
                return false;
            }

            if (IsKeyword("IF"))
            {
                Push(FrameKind.If);
                return false;
            }

            if (IsKeyword("CASE"))
            {
                Push(FrameKind.CaseStatement);
                return false;
            }

            if (IsKeyword("LOOP") || IsKeyword("REPEAT"))
            {
                Push(IsKeyword("LOOP") ? FrameKind.Loop : FrameKind.Repeat, labelled: labelled);
                _atStart = true;
                return false;
            }

            if (IsKeyword("WHILE") || IsKeyword("FOR"))
            {
                Push(IsKeyword("WHILE") ? FrameKind.While : FrameKind.For, awaitDo: true, labelled: labelled);
                return false;
            }

            if (_frames.Count > 0 && IsKeyword("DECLARE"))
            {
                _handler = HandlerState.Declare;
                return false;
            }

            if (StructureWords.Contains(Text()))
            {
                // END, ELSE, WHEN, UNTIL ...: not a statement of their own.
                return _frames.Count > 0 || Simple();
            }
        }

        if (_token.Kind is TokenKind.Word or TokenKind.Quoted)
        {
            // A plain statement, or a label if ':' follows.
            _pendingLabel = true;
            return false;
        }

        return _frames.Count > 0 || Simple();
    }

    /// <summary>The routine body does not start with a block: it is one statement without ';'.</summary>
    private bool Simple()
    {
        _phase = Phase.Inert;
        return false;
    }

    /// <summary>DECLARE {CONTINUE|EXIT|UNDO} HANDLER FOR condition[, ...] statement.</summary>
    private bool Handler()
    {
        switch (_handler)
        {
            case HandlerState.Declare:
                _handler = IsKeyword("CONTINUE") || IsKeyword("EXIT") || IsKeyword("UNDO") ? HandlerState.Kind : HandlerState.None;
                return false;

            case HandlerState.Kind:
                _handler = IsKeyword("HANDLER") ? HandlerState.Handler : HandlerState.None;
                return false;

            case HandlerState.Handler:
                _handler = IsKeyword("FOR") ? HandlerState.Condition : HandlerState.None;
                return false;

            case HandlerState.Condition:
                _handler = IsKeyword("SQLSTATE") ? HandlerState.SqlState
                    : IsKeyword("NOT") ? HandlerState.NotFound
                    : _token.Kind is TokenKind.Word or TokenKind.Quoted ? HandlerState.AfterCondition
                    : HandlerState.None;
                return false;

            case HandlerState.SqlState:
                if (!IsKeyword("VALUE"))
                {
                    _handler = _token.Kind == TokenKind.Quoted ? HandlerState.AfterCondition : HandlerState.None;
                }

                return false;

            case HandlerState.NotFound:
                _handler = IsKeyword("FOUND") ? HandlerState.AfterCondition : HandlerState.None;
                return false;

            case HandlerState.AfterCondition:
                if (IsPunctuation(','))
                {
                    _handler = HandlerState.Condition;
                    return false;
                }

                // The handler's statement starts here.
                _handler = HandlerState.None;
                _atStart = true;
                return true;

            default:
                _handler = HandlerState.None;
                return false;
        }
    }

    /// <summary>
    /// The token after an END: the block's keyword (END IF, END LOOP, ...) and then, for blocks
    /// and loops, an optional label. Returns true when the token still needs handling.
    /// </summary>
    private bool AfterEnd()
    {
        if (_closed is { } closed)
        {
            _closed = null;
            if (Suffix(closed.Kind) is { } suffix)
            {
                if (!IsKeyword(suffix))
                {
                    FailSuffix(closed, suffix);
                    return false;
                }

                _labelAllowed = closed.Labelled;
                return false;
            }

            _labelAllowed = closed.Labelled;
        }

        if (_labelAllowed)
        {
            _labelAllowed = false;
            if (_token.Kind == TokenKind.Word && !StructureWords.Contains(Text()))
            {
                return false;
            }
        }

        return true;
    }

    private bool Closed()
    {
        if (_dialect == SqlDialect.MySql && (_closed is not null || _labelAllowed) && !AfterEnd())
        {
            return false;
        }

        if (Problem is not null)
        {
            return false;
        }

        if (IsPunctuation(';'))
        {
            // The trailing ';' after the body: it ends the statement.
            return false;
        }

        Fail(_token.Start,
            $"Only one statement is allowed, but more SQL follows the END at {_location(_closedAt)} that closes the routine body. " +
            "Send each statement in its own call; one trailing ';' is fine.");
        return false;
    }

    /// <summary>At the end of the text: an END that still needs its keyword (END IF ...).</summary>
    private void CheckPendingSuffix()
    {
        if (_closed is { } closed && Suffix(closed.Kind) is { } suffix)
        {
            FailSuffix(closed, suffix);
        }
    }

    private void FailSuffix(Frame closed, string suffix) =>
        Fail(_closedAt,
            $"The END at {_location(_closedAt)} closes the {Describe(closed)} at {_location(closed.Index)}, so it must be written END {suffix}.");

    private static string? Suffix(FrameKind kind) => kind switch
    {
        FrameKind.If => "IF",
        FrameKind.CaseStatement => "CASE",
        FrameKind.Loop => "LOOP",
        FrameKind.While => "WHILE",
        FrameKind.Repeat => "REPEAT",
        FrameKind.For => "FOR",
        _ => null,
    };

    private static string Closer(FrameKind kind) => Suffix(kind) is { } suffix ? "END " + suffix : "END";

    private string Describe(Frame frame) => frame.Kind switch
    {
        FrameKind.Block when _dialect == SqlDialect.PostgreSql => "BEGIN ATOMIC",
        FrameKind.Block => "BEGIN",
        FrameKind.CaseStatement or FrameKind.CaseExpression => "CASE",
        _ => Suffix(frame.Kind)!,
    };

    private void Push(FrameKind kind, int? index = null, bool awaitDo = false, bool labelled = false) =>
        _frames.Add(new Frame(kind, index ?? _token.Start, awaitDo, labelled));

    private void Pop()
    {
        var frame = _frames[^1];
        _frames.RemoveAt(_frames.Count - 1);
        _closedAt = _token.Start;
        _atStart = false;
        if (_dialect == SqlDialect.MySql)
        {
            _closed = frame;
        }

        if (_frames.Count == 0)
        {
            _phase = Phase.Closed;
        }
    }

    /// <summary>
    /// Parenthesis depth after the current token (header phases). Keywords count only at depth 0.
    /// </summary>
    private int Parentheses()
    {
        if (IsPunctuation('('))
        {
            _parens++;
        }
        else if (IsPunctuation(')') && _parens > 0)
        {
            _parens--;
        }

        return _parens;
    }

    private string Text() => _sql[_token.Start.._token.End];

    private bool IsPunctuation(char c) => _token.Kind == TokenKind.Punctuation && _sql[_token.Start] == c;

    /// <summary>
    /// The current token is the keyword (any case), and not written after a <c>.</c>, where every
    /// engine reads a name.
    /// </summary>
    private bool IsKeyword(string keyword) =>
        _token.Kind == TokenKind.Word
        && _token.End - _token.Start == keyword.Length
        && _sql.AsSpan(_token.Start, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase)
        && !AfterDot();

    private bool AfterDot() => _previous.Kind == TokenKind.Punctuation && _sql[_previous.Start] == '.';

    /// <summary>
    /// END that may close a block. Only <c>name.end</c> or <c>`name`.end</c> written without spaces
    /// is a name for certain; anything else counts, which at worst closes a body early and gets
    /// the statement rejected.
    /// </summary>
    private bool IsEnd()
    {
        if (_token.Kind != TokenKind.Word
            || _token.End - _token.Start != 3
            || !_sql.AsSpan(_token.Start, 3).Equals("END", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!AfterDot() || _previous.End != _token.Start || _beforePrevious.End != _previous.Start)
        {
            return true;
        }

        var qualifier = _sql[_beforePrevious.Start];
        var isName = _beforePrevious.Kind switch
        {
            TokenKind.Word => !char.IsAsciiDigit(qualifier),
            TokenKind.Quoted => qualifier == '`' || qualifier == '[' || (qualifier == '"' && _dialect != SqlDialect.MySql),
            _ => false,
        };

        return !isName;
    }

    private void Fail(int index, string message)
    {
        Problem ??= new BodyProblem(index, message);
        _phase = Phase.Failed;
    }

    private readonly record struct Token(TokenKind Kind, int Start, int End);

    /// <param name="Labelled">Written <c>label: BEGIN</c> (or a labelled loop): its END may repeat the label.</param>
    private readonly record struct Frame(FrameKind Kind, int Index, bool AwaitDo, bool Labelled = false);
}
