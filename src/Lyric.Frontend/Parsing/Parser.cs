using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;

namespace Lyric.Parsing;

/// <summary>
/// The Lyric parser.
/// Recursive descent for expressions, types, statements and declarations, with a Pratt loop for
/// the operator precedence.
///
/// Error strategy: never throw. Every error goes as a Diagnostic (LYR-PAR####) to
/// the <see cref="DiagnosticEngine"/>; the parser produces an ErrorExpr or ErrorType and carries
/// on as best it can, so one run reports several errors.
/// </summary>
public sealed partial class Parser
{
    private readonly TokenBuffer _buffer;
    private readonly SourceManager _sm;
    private readonly DiagnosticEngine _de;

    // Whether 'IDENT { … }' may be read as a struct initializer. Ambient: at the start of an
    // false at the start of a statement, where it would be ambiguous with a block, and true again
    // inside delimiters through ParseSubExpr.
    private bool _allowStructInit = true;
    private bool _allowTail; // inside a value block's own statement list (see ParseBlock)

    /// <summary>Set while the FIRST primary of a match-arm guard is parsed: a '(' there opens a
    /// group, not a lambda, because the arm's '=>' follows the guard.</summary>
    private int _unsafeBlocks; // how many 'unsafe { … }' enclose what is parsed
    private bool _guardHead;

    /// <summary>Set while a match-arm guard is parsed, outside any delimiter: a bare name before
    /// '=>' is then the guard's last operand, not a one-parameter lambda ('x if a + b => …').
    /// Inside parentheses or brackets the flag is off, so 'x if xs.any(y => y > 0) => …' keeps
    /// its lambda.</summary>
    private bool _inGuard;

    public Parser(SourceManager sm, FileId id, DiagnosticEngine de)
    {
        _sm = sm;
        _de = de;
        _buffer = new TokenBuffer(sm, id, de);
    }

    private Parser(SourceManager sm, DiagnosticEngine de, TokenBuffer buffer)
    {
        _sm = sm;
        _de = de;
        _buffer = buffer;
    }

    /// <summary>
    /// The function declared at <paramref name="span"/>, parsed again into nodes of its own — the
    /// same text, the same spans, nothing shared with the first parse (a body set in place
    /// once per field, or per conformer, is checked once per round). Its attributes are the first
    /// parse's and are skipped; what the parse reports, the first one did.
    /// </summary>
    public static FunctionDecl? FunctionAt(SourceManager sm, List<Token> tokens, Span span)
    {
        var de = new DiagnosticEngine(sm);
        var parser = new Parser(sm, de, TokenBuffer.Range(span.File, de, tokens, span));
        var start = parser._buffer.Current.Span;
        if (parser.AtAttributeStart) parser.ParseAttributeList();
        var visibility = parser.ParseVisibility();
        var isStatic = parser._buffer.Match(TokenKind.Static);
        return parser._buffer.Check(TokenKind.Fn) || parser._buffer.Check(TokenKind.Mut) || parser._buffer.Check(TokenKind.Inline)
            ? parser.ParseFunctionDecl(visibility, start, isStatic)
            : null;
    }

    /// <summary>
    /// The '///' blocks of this file, keyed by the source offset of what follows them. A side table
    /// rather than a field on <see cref="Decl"/>: the AST records stay untouched, and so does every
    /// pattern match over them.
    /// </summary>
    /// <remarks>Consumers look a declaration up through <see cref="DocOf"/>.</remarks>
    public IReadOnlyDictionary<int, string> DocComments => _buffer.DocComments;

    /// <summary>The doc comment written above <paramref name="node"/>, or <c>null</c>.</summary>
    public string? DocOf(Node node) => _buffer.DocComments.GetValueOrDefault(node.Span.Start);

    // ---------------------------------------------------------------------
    // Public entry point: exactly ONE expression.
    // ---------------------------------------------------------------------

    public Expr ParseExpression()
    {
        var expr = ParseExpr(0);
        if (!_buffer.AtEnd)
            _de.Report("LYR-PAR0001", Severity.Error, _buffer.Current.Span,
                $"unexpected token after expression: {Shown(_buffer.Current)}");
        return expr;
    }

    /// <summary>Exactly one expression, or a value block where the text opens with
    /// <c>{</c>: what a macro's expansion writes for an <c>Expr</c> that is a spliced block
    /// which no written expression starts with.</summary>
    public Expr ParseExpressionOrBlock()
    {
        if (!_buffer.Check(TokenKind.LBrace)) return ParseExpression();
        var block = ParseValueBlock();
        if (!_buffer.AtEnd)
            _de.Report("LYR-PAR0001", Severity.Error, _buffer.Current.Span,
                $"unexpected token after expression: {Shown(_buffer.Current)}");
        return block;
    }

    // ---------------------------------------------------------------------
    // The Pratt core: binary, assignment, range and cast operators.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Binding powers as (left, right). left &lt; right means left-associative, left &gt; right
    /// means right-associative, and (-1, -1) means no infix operator.
    /// The values mirror the precedence table: higher binds tighter.
    /// </summary>
    private static (int left, int right) BindingPower(TokenKind op) => op switch
    {
        TokenKind.As => (27, 28),
        TokenKind.Is => (11, 12), // the comparison level, like '<' (08 line 11)

        TokenKind.Star or TokenKind.Slash or TokenKind.Percent or TokenKind.StarPercent => (25, 26),
        TokenKind.Plus or TokenKind.Minus or TokenKind.PlusPercent or TokenKind.MinusPercent => (23, 24),
        TokenKind.Shl or TokenKind.Shr => (21, 22),
        TokenKind.DotDot or TokenKind.DotDotEqual => (19, 20), // non-associative, checked explicitly below
        TokenKind.Amp => (17, 18),
        TokenKind.Caret => (15, 16),
        TokenKind.Pipe => (13, 14),
        TokenKind.Less or TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual => (11, 12),
        TokenKind.In or TokenKind.NotIn => (11, 12), // membership, at the comparisons' level (08 line 11)
        TokenKind.EqualEqual or TokenKind.ExclamationEqual => (9, 10),
        TokenKind.AmpAmp => (7, 8),
        TokenKind.PipePipe => (5, 6),
        TokenKind.QuestionQuestion => (3, 2), // right-associative

        // Assignments, right-associative.
        TokenKind.Equal or TokenKind.PlusEqual or TokenKind.MinusEqual or TokenKind.StarEqual
            or TokenKind.SlashEqual or TokenKind.PercentEqual or TokenKind.ShlEqual or TokenKind.ShrEqual
            or TokenKind.PlusPercentEqual or TokenKind.MinusPercentEqual or TokenKind.StarPercentEqual
            or TokenKind.AmpEqual or TokenKind.PipeEqual or TokenKind.CaretEqual or TokenKind.AmpAmpEqual
            or TokenKind.PipePipeEqual or TokenKind.QuestionQuestionEqual => (1, 0),

        _ => (-1, -1)
    };

    /// <summary>
    /// How deeply expressions and types may nest before the parse refuses (§12.4).
    ///
    /// <para>NOT a language rule, and the specification says so: the depth belongs to a thread's
    /// stack, not to Lyric, so §12.4 fixes only a FLOOR of 128 and that reaching the bound is
    /// reported rather than crashed into. Without it a file of 50,000 nested parentheses took the
    /// whole process down — `Stack overflow.` on stderr, no code, no position — and it killed
    /// `lyrls` and `lyrdbg` just as readily, because they run this parser.</para>
    ///
    /// <para>MEASURED on the whole pipeline rather than on this file: nesting of 350 compiles, 450
    /// takes the process down. So the bound is not "as much as we can get away with" — 192 is 1.5x
    /// the floor the specification requires and roughly half the shallowest measured failure, which
    /// leaves room for a host with less stack than a console process, such as a language server's
    /// thread pool. The first attempt was 512, ABOVE the ceiling, and changed nothing at all.</para>
    ///
    /// <para>The number alone does not hold: a level costs what the build makes of it, about 8 KiB
    /// in a Debug build, so a thread of 1.5 MiB (Windows' default) was spent at level 178 and the
    /// process died below its own bound. So each level also asks the runtime for stack, and an
    /// answer of no is this bound reached early. The number stays for what it gives: one limit on
    /// every host that has the stack for it.</para>
    /// </summary>
    internal const int MaxNesting = 192;

    private int _depth;
    private bool _namesPointers;

    /// <summary>
    /// Thrown when the bound is reached and caught in <c>ParseModule</c>, which reports it once.
    ///
    /// <para>An exception rather than an error node: the recursion has to STOP, and every frame
    /// between here and the top would otherwise have to check a flag and invent something to
    /// return. Nothing else in this parser unwinds, which is the point — this is the one failure
    /// that cannot be recovered from where it happens.</para>
    /// </summary>
    private sealed class NestingTooDeep(Span at) : Exception
    {
        public Span At { get; } = at;
    }

    /// <summary>
    /// For the recursions the bound does not count — a chain of prefix operators, statements
    /// inside statements, patterns inside patterns —: they end where the stack ends. Counting them
    /// would refuse programs that compile today, a long <c>else if</c> chain first of all.
    /// </summary>
    private void NeedStack()
    {
        if (!StackGuard.HasRoom()) throw new NestingTooDeep(_buffer.Current.Span);
    }

    private Expr ParseExpr(int minBp)
    {
        if (++_depth > MaxNesting || !StackGuard.HasRoom()) { _depth--; throw new NestingTooDeep(_buffer.Current.Span); }
        if (minBp != 0)
        {
            try { return ParseExprInner(minBp); }
            finally { _depth--; }
        }

        // A whole expression — a statement's, an argument, what stands in parentheses, a branch:
        // the marks to the right of its operators cover up to its end, which is known now.
        var from = _buffer.Current.Span.Start;
        _marks.Add(null);
        try
        {
            var expr = ParseExprInner(0);
            if (_marks[^1] is { } marks)
                foreach (var mark in marks) (mark.From, mark.End) = (from, Whole(expr).End);
            return expr;
        }
        finally
        {
            _marks.RemoveAt(_marks.Count - 1);
            _depth--;
        }
    }

    /// <summary>A token as a message says it: as it is written — <c>';'</c>, <c>'while'</c> —, or the
    /// end of the file.</summary>
    private string Shown(Token token)
    {
        if (token.TokenKind == TokenKind.Eof || token.Span.End <= token.Span.Start) return "the end of the file";
        var text = _sm.GetText(token.Span.File)[token.Span.Start..token.Span.End];
        return text.Length > 24 ? $"'{text[..21]}…'" : $"'{text}'";
    }

    /// <summary>The marks to the right of an operator in each expression being read, innermost
    /// last (<see cref="TryReach"/>); <c>null</c> for an expression that has met none — nearly
    /// every one.</summary>
    private readonly List<List<TryReach>?> _marks = new();

    private Expr ParseExprInner(int minBp)
    {
        // An operand at binding power 0 starts an expression — a binding's value, an argument, a
        // return, the right of an '=' — which is where 'try' may stand.
        var left = ParsePrefix(atStart: minBp == 0);

        while (true)
        {
            var word = WordOperator(left);
            var op = word ?? _buffer.Current.TokenKind;
            var (leftBp, rightBp) = BindingPower(op);
            if (leftBp < minBp) break; // covers (-1, -1) as well
            if (word is not null) ReportWordOperator();

            // 'as': the right-hand side is a type, not an expression.
            if (op == TokenKind.As)
            {
                _buffer.Advance();
                if (ParseCastBeforeComparison(left) is { } cast)
                {
                    left = cast;
                    continue;
                }
                var type = ParseType();
                left = new CastExpr(left, type, Span.Union(Whole(left), type.Span));
                continue;
            }

            // 'is': the right-hand side is a type as well.
            if (op == TokenKind.Is)
            {
                _buffer.Advance();
                var type = ParseType();
                left = new TypeTestExpr(left, type, Span.Union(Whole(left), type.Span));
                left = RefuseChain(left, op, rightBp);
                continue;
            }

            // Range: not chainable. 'a..' before ']' is the view to the end, which
            // only an index can close that way.
            if (op is TokenKind.DotDot or TokenKind.DotDotEqual)
            {
                var opTok = _buffer.Advance();
                if (_buffer.Check(TokenKind.RBracket))
                {
                    left = new SliceRangeExpr(left, null, op == TokenKind.DotDotEqual, Span.Union(Whole(left), opTok.Span));
                    continue;
                }
                var high = ParseExpr(rightBp);
                left = new RangeExpr(left, high, op == TokenKind.DotDotEqual, Span.Union(Whole(left), Whole(high)));
                if (_buffer.Current.TokenKind is TokenKind.DotDot or TokenKind.DotDotEqual)
                    _de.Report("LYR-PAR0005", Severity.Error, _buffer.Current.Span, "range operator is not chainable");
                continue;
            }

            // Assignment, compound included: an AssignExpr with an optional base operator.
            if (Operators.TryMapAssign(op, out var compound))
            {
                _buffer.Advance();

                // The right of an '=' is a value position again, so a struct initializer is
                // allowed there. 'ParseExprStmt' turns the flag off for the whole statement,
                // because a statement must not begin with 'Foo { … }' — ambiguous with a block.
                // The ambiguity concerns the START only: no block can stand after an '='.
                var value = ParseSubExpr(rightBp);
                left = new AssignExpr(left, compound, value, Span.Union(Whole(left), Whole(value)));
                continue;
            }

            // The remaining binary operators. The right of '??' may be a value block:
            // 'x ?? { return 0; }' — nothing else an operand begins with is a brace.
            _buffer.Advance();
            var right = op == TokenKind.QuestionQuestion && _buffer.Check(TokenKind.LBrace) ? ParseValueBlock() : ParseExpr(rightBp);
            left = new BinaryExpr(left, Operators.MapBinary(op), right, Span.Union(Whole(left), Whole(right)));
            left = RefuseChain(left, op, rightBp);
        }

        return left;
    }

    /// <summary><c>and</c> or <c>or</c> behind an operand, on its line and before another: another
    /// language's <c>&amp;&amp;</c> and <c>||</c>. Both are names here, and no name stands there.</summary>
    private TokenKind? WordOperator(Expr left)
    {
        var cur = _buffer.Current;
        if (cur.TokenKind != TokenKind.Identifier) return null;
        var text = _sm.Slice(cur.Span);
        var op = text.SequenceEqual("and") ? TokenKind.AmpAmp
            : text.SequenceEqual("or") ? TokenKind.PipePipe
            : (TokenKind?)null;
        if (op is null || !(OperandFollows() || _buffer.Peek(1).TokenKind == TokenKind.LParen)) return null;
        return _sm.LocateEnd(Whole(left)).Line == _sm.LocateStart(cur.Span).Line ? op : null;
    }

    private void ReportWordOperator()
    {
        var span = _buffer.Current.Span;
        var word = _sm.Slice(span).ToString();
        var written = word == "and" ? "&&" : "||";
        _de.Report(new Diagnostic("LYR-PAR0016", Severity.Error, span, $"'{word}' is written '{written}'",
            [DiagnosticNote.Suggest($"write '{written}'", new Replacement(span, written, Applicability.Safe))]));
    }

    /// <summary>Whether what follows the name at the cursor begins an operand of its own, which Lyric
    /// never writes behind a name. 'with {' continues the name: it copies the value the name holds.</summary>
    private bool OperandFollows()
    {
        var next = _buffer.Peek(1);
        return BeginsOperand(next) && !(next.TokenKind == TokenKind.Identifier && _sm.Slice(next.Span).SequenceEqual("with")
                                        && _buffer.Peek(2).TokenKind == TokenKind.LBrace);
    }

    /// <summary>A token that begins an operand.</summary>
    private static bool BeginsOperand(Token token) => token.TokenKind is TokenKind.Identifier or TokenKind.IntLiteral
        or TokenKind.FloatLiteral or TokenKind.StringLiteral or TokenKind.CharLiteral or TokenKind.True
        or TokenKind.False or TokenKind.Null or TokenKind.Exclamation;

    /// <summary><c>not x</c>, another language's <c>!x</c>. Not <c>not(x)</c>, which calls a function
    /// of that name, nor <c>not!</c>, which unwraps a value of that name.</summary>
    private bool NotAhead() =>
        _sm.Slice(_buffer.Current.Span).SequenceEqual("not") && OperandFollows()
        && _buffer.Peek(1).TokenKind != TokenKind.Exclamation
        && _sm.LocateEnd(_buffer.Current.Span).Line == _sm.LocateStart(_buffer.Peek(1).Span).Line;

    /// <summary>Said once and read as <c>!x</c>. The change waits for a reader where a comparison
    /// follows: 'not a == b' negates the comparison elsewhere, '!a == b' negates 'a'.</summary>
    private UnaryExpr ParseNot()
    {
        var word = _buffer.Advance();
        var after = _buffer.Current.Span;
        var operand = ParsePrefix();
        var compared = ChainLevel(_buffer.Current.TokenKind) is not null;
        _de.Report(new Diagnostic("LYR-PAR0002", Severity.Error, word.Span, "'not' is written '!'",
            [DiagnosticNote.Suggest("write '!'", new Replacement(new Span(word.Span.File, word.Span.Start, after.Start), "!",
                compared ? Applicability.NeedsReview : Applicability.Safe))]));
        return new UnaryExpr(UnaryOp.Not, operand, Span.Union(word.Span, Whole(operand)));
    }

    /// <summary><c>C::R</c>, another language's <c>C.R</c>: said, and read as the '.' it stands for.
    /// '::' is the interfaces a type carries, and no member follows it.</summary>
    private bool MatchDoubleColon()
    {
        if (!_buffer.Check(TokenKind.ColonColon) || _buffer.Peek(1).TokenKind != TokenKind.Identifier) return false;
        var span = _buffer.Advance().Span;
        _de.Report(new Diagnostic("LYR-PAR0002", Severity.Error, span,
            "a member is written behind '.' — '::' names the interfaces a type carries",
            [DiagnosticNote.Suggest("write '.'", new Replacement(span, ".", Applicability.Safe))]));
        return true;
    }

    /// <summary>Whether <c>-&gt;</c> follows the parentheses at the cursor: a function type written
    /// without its <c>fn</c>.</summary>
    private bool ArrowBehindParentheses()
    {
        var depth = 0;
        for (var i = 0; ; i++)
        {
            var kind = _buffer.Peek(i).TokenKind;
            if (kind == TokenKind.LParen) depth++;
            else if (kind == TokenKind.RParen && --depth == 0) return _buffer.Peek(i + 1).TokenKind == TokenKind.Arrow;
            else if (kind is TokenKind.Eof or TokenKind.LBrace or TokenKind.RBrace or TokenKind.Semicolon) return false;
        }
    }

    private FunctionType ParseFunctionTypeWithoutWord()
    {
        var at = _buffer.Current.Span;
        var fn = ParseFunctionType(wordless: true);
        var written = "fn" + _sm.Slice(fn.Span).ToString();
        _de.Report(new Diagnostic("LYR-PAR0011", Severity.Error, fn.Span, $"a function type begins with 'fn' — write '{written}'",
            [DiagnosticNote.Suggest("write 'fn'", new Replacement(new Span(at.File, at.Start, at.Start), "fn", Applicability.Safe))]));
        return fn;
    }

    /// <summary>
    /// A comparison, a type test and an equality do not chain: 'a < b < c' compared a bool with
    /// 'c' and was a type error far from the point, 'a == b == c' and 'x is A is B' were taken in
    /// silence. Said once, at the second operator; the rest of the chain is read and set aside —
    /// after an 'is' a type —, so nothing else is said about it.
    /// </summary>
    private Expr RefuseChain(Expr left, TokenKind op, int rightBp)
    {
        if (ChainLevel(op) is not { } level || ChainLevel(_buffer.Current.TokenKind) != level) return left;
        var next = _buffer.Current.TokenKind;
        _de.Report("LYR-PAR0059", Severity.Error, _buffer.Current.Span, level switch
        {
            1 when op == TokenKind.Is || next == TokenKind.Is
                => "'is' does not chain with a comparison or another 'is' — 'x is A is B' would test a bool; write 'x is A && x is B'",
            1 => "a comparison does not chain — 'a < b < c' would compare a bool with 'c'; write 'a < b && b < c'",
            _ => "'==' and '!=' do not chain — compare twice and join with '&&', or group one: '(a == b) == c'",
        });
        while (ChainLevel(_buffer.Current.TokenKind) == level)
        {
            var isTest = _buffer.Advance().TokenKind == TokenKind.Is;
            var restSpan = isTest ? ParseType().Span : Whole(ParseExpr(rightBp));
            left = new ErrorExpr(Span.Union(Whole(left), restSpan));
        }
        return left;
    }

    /// <summary>The non-associative levels of the precedence table: 1 the comparisons, the
    /// membership tests and the type test, 2 the equalities; <c>null</c> for an operator that chains.</summary>
    private static int? ChainLevel(TokenKind op) => op switch
    {
        TokenKind.Less or TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual
            or TokenKind.In or TokenKind.NotIn or TokenKind.Is => 1,
        TokenKind.EqualEqual or TokenKind.ExclamationEqual => 2,
        _ => null,
    };

    // ---------------------------------------------------------------------
    // Prefix and postfix levels.
    // ---------------------------------------------------------------------

    private Expr ParsePrefix(bool atStart = false)
    {
        NeedStack();
        var op = _buffer.Current.TokenKind;
        // 'try e': the mark covers EVERYTHING to its right — 'try a +
        // b' is 'try (a + b)'. It may also stand to the right of an operator (
        // Swift refuses that): there it covers from where it stands to the end of the expression,
        // and what stands left of it is not covered. 'try {' is the block form, which only a
        // statement starts.
        if (op is TokenKind.Try && _buffer.Peek(1).TokenKind is not TokenKind.LBrace)
        {
            var kw = _buffer.Advance();
            // 'try?' and 'try!': the sign written against the keyword. With a space between,
            // '!' is the negation of what follows — 'try !done()' marks 'not done()'.
            var kind = TryKind.Propagate;
            var keyword = kw.Span;
            if (_buffer.Current.TokenKind is TokenKind.Question or TokenKind.Exclamation
                && _buffer.Current.Span.Start == kw.Span.End)
            {
                var sign = _buffer.Advance();
                kind = sign.TokenKind == TokenKind.Question ? TryKind.Optional : TryKind.Force;
                keyword = Span.Union(kw.Span, sign.Span);
            }
            var spelled = _sm.Slice(keyword).ToString();
            if (kind != TryKind.Propagate && _buffer.Check(TokenKind.LBrace))
            {
                ReportTryBlock(keyword, spelled);
                var block = ParseBlock(valueBlock: true);
                return new ErrorExpr(Span.Union(kw.Span, block.Span));
            }
            // To the right of an operator the plain mark is a mark and nothing else: it changes
            // no value, so where it stands changes no grouping. 'try?' and 'try!' are worth
            // something else than what they cover, and so is a 'try' with clauses — WHAT they
            // cover has to be unmistakable, and they stand at its start.
            TryReach? reach = null;
            if (!atStart)
            {
                if (kind == TryKind.Propagate && _marks.Count > 0) (_marks[^1] ??= new()).Add(reach = new TryReach());
                else
                    _de.Report("LYR-PAR0050", Severity.Error, keyword,
                        $"'{spelled}' is worth something else than what it covers, so it stands at the start of the "
                        + $"expression it covers — '{spelled} a + b', not 'a + {spelled} b'");
            }
            var marked = atStart ? ParseExpr(0) : ParsePrefix();

            // 'try e catch (x: A) v': the clauses belong to the nearest 'try' on their left,
            // so a clause body that is a 'try' of its own takes the clauses after it.
            var catches = new List<CatchClause>();
            while (_buffer.Check(TokenKind.Catch))
                catches.Add(ParseCatch(expressionForm: true));
            if (catches.Count > 0 && kind != TryKind.Propagate)
                _de.Report("LYR-PAR0051", Severity.Error, catches[0].Span,
                    $"'{spelled}' takes every error itself — a 'catch' clause belongs to a plain 'try'");
            else if (catches.Count > 0 && reach is not null)
                _de.Report("LYR-PAR0050", Severity.Error, keyword,
                    "a 'try' with clauses is worth its clauses' values, so it stands at the start of the expression "
                    + "it covers — 'try a + b catch (e) 0', not 'a + try b catch (e) 0'");
            var end = catches.Count > 0 ? catches[^1].Span : Whole(marked);
            return new TryExpr(marked, Span.Union(kw.Span, end))
                { KeywordSpan = keyword, Kind = kind, Catches = catches.ToArray(), Reach = reach };
        }
        // '&x' marks the argument of a place parameter; ParseArguments takes the mark before it
        // gets here. Elsewhere it is an address, which only an 'unsafe' block has — the checker
        // asks what expects it. One outside is read past, so it gives one message and the rest
        // still parses.
        if (op is TokenKind.Amp)
        {
            var mark = _buffer.Advance();
            if (_unsafeBlocks > 0)
            {
                var place = ParsePrefix();
                return new UnaryExpr(UnaryOp.Place, place, Span.Union(mark.Span, Whole(place)));
            }
            _de.Report(new Diagnostic("LYR-PAR0054", Severity.Error, mark.Span,
                "'&' stands here as a value: the address of its operand, which only an 'unsafe { … }' block gives")
            {
                Notes = [DiagnosticNote.Help("where no pointer is meant, remove it — '&x' marks an argument")],
            });
            return ParsePrefix(atStart);
        }
        // '^' at the start of an operand is the from-end index; between operands it
        // is still the exclusive or, which the binary loop takes before this is asked.
        if (op is TokenKind.Exclamation or TokenKind.Minus or TokenKind.Tilde or TokenKind.Inc or TokenKind.Dec or TokenKind.Caret)
        {
            var opTok = _buffer.Advance();
            var operand = ParsePrefix();
            return new UnaryExpr(Operators.MapPrefix(op), operand, Span.Union(opTok.Span, Whole(operand)));
        }
        if (op is TokenKind.Identifier && NotAhead()) return ParseNot();
        if (op is TokenKind.Throw) // 'x ?? throw e': a prefix, so 'throw e ?? f' is not 'throw (e ?? f)'
        {
            var kw = _buffer.Advance();
            var value = ParsePrefix();
            return new ThrowExpr(value, Span.Union(kw.Span, Whole(value)));
        }
        // 'comptime if (c) a else b' in expression position: the arms are
        // expressions, the condition a site; in a round that decides it, the chosen arm alone is
        // checked — a '@Shared' field's clone is the field itself, and the other arm names a
        // 'clone' the field's type need not have.
        if (_buffer.Check(TokenKind.Comptime) && _buffer.Peek(1).TokenKind == TokenKind.If)
        {
            var kw = _buffer.Advance();
            _buffer.Advance(); // if
            _buffer.Expect(TokenKind.LParen, "LYR-PAR0003", "expected '(' after 'comptime if'");
            var condition = ParseExpr(0);
            _buffer.Expect(TokenKind.RParen, "LYR-PAR0003", "expected ')' after the condition");
            var then = ParseSubExpr();
            _buffer.Expect(TokenKind.Else, "LYR-PAR0061", "a 'comptime if' in expression position chooses between two: expected 'else'");
            var other = ParseSubExpr();
            return new ComptimeIfExpr(new ComptimeExpr(condition, condition.Span), then, other, Span.Union(kw.Span, Whole(other)));
        }
        // 'comptime e' and 'comptime { … }': a word, whose
        // block is a value block — its last expression the value.
        if (_buffer.Check(TokenKind.Comptime))
        {
            var kw = _buffer.Advance();
            Expr inner = _buffer.Check(TokenKind.LBrace) ? ParseValueBlock() : ParsePrefix();
            return new ComptimeExpr(inner, Span.Union(kw.Span, Whole(inner)));
        }
        return ParsePostfix(ParsePrimary());
    }

    /// <summary>
    /// Are these the type arguments of a call — <c>f&lt;int&gt;(…)</c> — or a comparison chain?
    ///
    /// <para>A pure token scan rather than speculative parsing.
    /// matters: <see cref="ParseType"/> reports diagnostics, and a guess that turns out wrong must
    /// leave no error behind. The scan here reports nothing; it counts brackets and looks at what
    /// follows the closing <c>&gt;</c>.</para>
    ///
    /// <para>The rule: they are type arguments when only tokens that can occur in a type expression
    /// stand between the <c>&lt;</c> and its match, and a <c>(</c> follows immediately.</para>
    ///
    /// <para>Conservative by design: in doubt it is a comparison. A misread comparison gives an
    /// understandable type error; a misread type argument list gives a parser error where the user
    /// suspects nothing.</para>
    /// </summary>
    private bool LooksLikeCallTypeArguments()
    {
        var depth = 0;
        var open = new OpenBrackets();

        for (var offset = 0; ; offset++)
        {
            // a ')' or ']' that closes nothing opened behind the '<' ends the list unbalanced (02 §7
            // rule 1): 'f((a < b), c > (d))' is two comparisons
            if (!open.Count(_buffer.Peek(offset).TokenKind)) return false;
            switch (_buffer.Peek(offset).TokenKind)
            {
                case TokenKind.Less:
                    depth++;
                    break;

                case TokenKind.Greater:
                    depth--;
                    // Closed: the next token alone decides now.
                    if (depth == 0) return open.None && _buffer.Peek(offset + 1).TokenKind == TokenKind.LParen;
                    break;

                // '>>' closes two: 'read<List<int>>()' (the
                // lexer's one token read as an operator here, and the '<' became a comparison)
                case TokenKind.Shr:
                    depth -= 2;
                    if (depth == 0) return open.None && _buffer.Peek(offset + 1).TokenKind == TokenKind.LParen;
                    if (depth < 0) return false;
                    break;

                // What may occur in a type expression: named types with
                // Paths, arrays, optionals, function types, tuples.
                case TokenKind.Identifier:
                case TokenKind.Comma:
                case TokenKind.Dot:
                case TokenKind.LBracket:
                case TokenKind.RBracket:
                case TokenKind.Question:
                case TokenKind.Arrow:
                case TokenKind.Fn:
                case TokenKind.LParen:
                case TokenKind.RParen:
                    break;
                case TokenKind.Star or TokenKind.Mut or TokenKind.QuestionQuestion when IsTypeMarkAt(offset):
                    break;
                case TokenKind.Mut when offset > 0 && _buffer.Peek(offset - 1).TokenKind == TokenKind.Less:
                    break; // 'Slice<mut T>'
                case TokenKind.StringLiteral when IsExternAbiAt(offset):
                    break;
                case TokenKind.IntLiteral when offset > 0 && (IsValueArgumentAt(offset) || IsArrayLengthAt(offset)):
                    break;

                // Anything else cannot be a type, so the '<' was a comparison.
                default:
                    return false;
            }

            // A type argument list is short. The bound keeps a '<' anywhere in the source from
            // scanning half the buffer before giving up.
            if (offset > 64) return false;
        }
    }

    /// <summary>The parentheses and brackets a lookahead over type arguments has passed and not
    /// seen closed.</summary>
    private struct OpenBrackets
    {
        private int _parens, _brackets;

        public readonly bool None => _parens == 0 && _brackets == 0;

        /// <summary>False where <paramref name="token"/> closes one that was not opened.</summary>
        public bool Count(TokenKind token) => token switch
        {
            TokenKind.LParen => ++_parens > 0,
            TokenKind.RParen => --_parens >= 0,
            TokenKind.LBracket => ++_brackets > 0,
            TokenKind.RBracket => --_brackets >= 0,
            _ => true,
        };
    }

    private Expr ParsePostfix(Expr operand)
    {
        while (true)
        {
            switch (_buffer.Current.TokenKind)
            {
                case TokenKind.Dot when _buffer.Peek(1).TokenKind == TokenKind.LBracket:
                {
                    // 'e.[f]': the field a 'comptime for' over 'std.meta.fields' names;
                    // 'e.[v, p]' the payload field 'p' of the variant 'v'; 'E.[v]' the
                    // variant 'v' of the enum 'E', and 'E.[v] { … }' one built field by field
                    _buffer.Advance();
                    _buffer.Advance();
                    var info = ParseExpr(0);
                    if (_buffer.Match(TokenKind.Comma))
                    {
                        var field = ParseExpr(0);
                        var closePayload = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0003", "expected ']' after the payload field's info");
                        operand = new PayloadByInfoExpr(operand, info, field, Span.Union(Whole(operand), closePayload.Span));
                        break;
                    }
                    var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0003", "expected ']' after the field's info");
                    if (_buffer.Check(TokenKind.LBrace) && InfoInitializerAhead(0))
                    {
                        var (fields, rounds, end) = ParseInitItems();
                        operand = new VariantInitExpr(operand, info, fields, rounds, Span.Union(Whole(operand), end));
                        break;
                    }
                    operand = new FieldByInfoExpr(operand, info, Span.Union(Whole(operand), close.Span));
                    break;
                }
                case TokenKind.ColonColon when MatchDoubleColon():
                {
                    var member = _buffer.Advance();
                    operand = new MemberExpr(operand, _sm.Slice(member.Span).ToString(), false,
                        Span.Union(Whole(operand), member.Span)) { MemberSpan = member.Span };
                    break;
                }
                case TokenKind.Dot:
                {
                    _buffer.Advance();
                    // 't.0': the element of a tuple by position. The lexer hands the
                    // number over as a literal; 't.0.1' arrives as the float '0.1' and is two
                    // members, as Rust reads it.
                    if (_buffer.Current.TokenKind is TokenKind.IntLiteral or TokenKind.FloatLiteral)
                    {
                        var number = _buffer.Advance();
                        var text = _sm.Slice(number.Span).ToString();
                        if (text.All(char.IsAsciiDigit))
                        {
                            operand = new MemberExpr(operand, text, false, Span.Union(Whole(operand), number.Span)) { MemberSpan = number.Span };
                            break;
                        }
                        var dot = text.IndexOf('.');
                        if (dot > 0 && text[..dot].All(char.IsAsciiDigit) && text[(dot + 1)..].All(char.IsAsciiDigit))
                        {
                            var firstSpan = new Span(number.Span.File, number.Span.Start, number.Span.Start + dot);
                            var secondSpan = new Span(number.Span.File, number.Span.Start + dot + 1, number.Span.End);
                            operand = new MemberExpr(operand, text[..dot], false, Span.Union(Whole(operand), firstSpan)) { MemberSpan = firstSpan };
                            operand = new MemberExpr(operand, text[(dot + 1)..], false, Span.Union(Whole(operand), secondSpan)) { MemberSpan = secondSpan };
                            break;
                        }
                        _de.Report("LYR-PAR0003", Severity.Error, number.Span, $"expected member name after '.', got {text}");
                        break;
                    }
                    var name = ExpectMemberName("'.'");
                    operand = new MemberExpr(operand, name.Text, false,
                        Span.Union(Whole(operand), name.Span)) { MemberSpan = name.Span };
                    break;
                }
                case TokenKind.QuestionDot:
                {
                    _buffer.Advance();
                    var name = ExpectMemberName("'?.'");
                    operand = new MemberExpr(operand, name.Text, true,
                        Span.Union(Whole(operand), name.Span)) { MemberSpan = name.Span };
                    break;
                }
                case TokenKind.LBracket:
                {
                    _buffer.Advance();
                    var index = ParseIndexElement();
                    var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close index");
                    operand = new IndexExpr(operand, index, Span.Union(Whole(operand), close.Span));
                    break;
                }
                // 'f<int>()' — explicit type arguments at a call site. Needed where the arguments
                // give nothing: a factory 'empty<T>(): List<T>' has none.
                case TokenKind.Less when LooksLikeCallTypeArguments():
                {
                    var around = _calleeOfTypeArguments;
                    _calleeOfTypeArguments = Whole(operand);
                    var typeArguments = ParseTypeArguments(out _);
                    _calleeOfTypeArguments = around;
                    _buffer.Expect(TokenKind.LParen, "LYR-PAR0008",
                        "expected '(' after type arguments");
                    var typedArgs = ParseArguments(out var typedNames, out var typedSpreads);
                    var typedClose = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008",
                        "expected ')' to close call");
                    operand = new CallExpr(operand, typedArgs,
                        Span.Union(Whole(operand), typedClose.Span), typeArguments)
                        { ArgumentNames = typedNames, Parenthesized = Parenthesized(typedArgs), Spreads = typedSpreads };
                    break;
                }

                case TokenKind.LParen:
                {
                    _buffer.Advance();
                    var args = ParseArguments(out var names, out var spreads);
                    var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close call");
                    operand = new CallExpr(operand, args, Span.Union(Whole(operand), close.Span))
                        { ArgumentNames = names, Parenthesized = Parenthesized(args), Spreads = spreads };
                    break;
                }
                case TokenKind.Inc:
                case TokenKind.Dec:
                case TokenKind.Exclamation:
                {
                    var opTok = _buffer.Advance();
                    operand = new PostfixExpr(operand, Operators.MapPostfix(opTok.TokenKind),
                        Span.Union(Whole(operand), opTok.Span));
                    break;
                }

                // 'p with { x = 1, pos.y = 2 }': a postfix, 'with' contextual, the
                // fields as in an initializer with a path allowed on the left.
                case TokenKind.Identifier when AtContextual("with") && _buffer.Peek(1).TokenKind == TokenKind.LBrace:
                {
                    _buffer.Advance(); // 'with'
                    _buffer.Advance(); // '{'
                    var fields = new List<WithField>();
                    while (!_buffer.Check(TokenKind.RBrace) && !_buffer.Check(TokenKind.Eof))
                    {
                        var first = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0003", "expected a field name in 'with'");
                        var path = new List<string> { _sm.Slice(first.Span).ToString() };
                        var fieldName = first.Span;
                        while (_buffer.Match(TokenKind.Dot))
                        {
                            var next = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0003", "expected a field name after '.'");
                            path.Add(_sm.Slice(next.Span).ToString());
                            fieldName = next.Span;
                        }
                        _buffer.Expect(TokenKind.Equal, "LYR-PAR0003", "expected '=' after the field in 'with'");
                        var value = ParseSubExpr();
                        fields.Add(new WithField(path.ToArray(), value, Span.Union(first.Span, value.Span)) { NameSpan = fieldName });
                        if (!_buffer.Match(TokenKind.Comma)) break;
                    }
                    var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close 'with'");
                    operand = new WithExpr(operand, fields.ToArray(), Span.Union(Whole(operand), close.Span));
                    break;
                }

                // 'xs.map { it * 2 }', 'run { … }', 'fold(0) { acc + it }': a block directly
                // after a callee or a call is its LAST argument, a lambda whose one parameter
                // is 'it'. A '{' after an expression opened nothing before this — every block
                // of the grammar follows a keyword or ')' — so no program changes meaning. The
                // one look-alike, a struct initializer 'Name { x = 1 }' in statement position
                // (§6.8 keeps it out of there), is told apart by its body: 'IDENT =' or '}'.
                // 'E.M { x = 1, y = 2 }' at the start of a statement: a member takes a trailing
                // block anywhere, and a list of fields is none
                case TokenKind.LBrace when operand is MemberExpr && !_allowStructInit && FieldListAhead(0):
                    operand = ParseRefusedInitializer(operand);
                    break;

                case TokenKind.LBrace when IsTrailingLambdaAhead(operand):
                {
                    var lambda = ParseTrailingLambda();
                    // The block joins the call as it was written. Built anew here, the call had
                    // lost the names of its arguments — 'apply(b: 1, a: 10) { … }' went
                    // by position, in silence — and the parentheses '@callerExpr' quotes.
                    operand = operand is CallExpr call && call.Arguments is not [.., LambdaExpr { Form: LambdaForm.Trailing }]
                        ? call with { Arguments = [.. call.Arguments, lambda], Span = Span.Union(call.Span, lambda.Span) }
                        : new CallExpr(operand, [lambda], Span.Union(Whole(operand), lambda.Span));
                    break;
                }
                // 'Point { x = 1 };' and 'run { total = 5 }' at the start of a statement: braces
                // that read as an initializer's, where none may stand (§6.8) — its value would be
                // dropped. One message, which also says what the second one most likely meant;
                // the braces are read past, so nothing follows from them.
                case TokenKind.LBrace when operand is IdentifierExpr && !_allowStructInit && InitializerBodyAhead(0):
                    operand = ParseRefusedInitializer(operand);
                    break;
                default:
                    return operand;
            }
        }
    }

    /// <summary>
    /// <c>x as float &lt; y</c>: a <c>&lt;</c> behind a type begins its arguments. Where none can
    /// be meant — the type takes none, or a value follows — that is said once, the parentheses
    /// are the fix, and the <c>&lt;</c> is read as the comparison it was written as. <c>null</c>
    /// for every other cast, which is read as ever.
    /// </summary>
    private CastExpr? ParseCastBeforeComparison(Expr operand)
    {
        if (_buffer.Current.TokenKind != TokenKind.Identifier || _buffer.Peek(1).TokenKind != TokenKind.Less)
            return null;
        var name = _sm.Slice(_buffer.Current.Span).ToString();
        var value = _buffer.Peek(2).TokenKind is TokenKind.IntLiteral or TokenKind.FloatLiteral
            or TokenKind.StringLiteral or TokenKind.CharLiteral or TokenKind.True or TokenKind.False
            or TokenKind.Minus;
        if (!value && Lyric.Sema.TypeFacts.FromBuiltinName(name) is null) return null;

        var word = _buffer.Advance().Span;
        var target = new NamedType([name], [], word) { NameSpan = word };
        var cast = new CastExpr(operand, target, Span.Union(Whole(operand), word));
        var written = _sm.Slice(cast.Span).ToString();
        _de.Report(new Diagnostic("LYR-PAR0011", Severity.Error, _buffer.Current.Span,
            $"a '<' behind 'as {name}' begins type arguments — to compare, write '({written}) <'",
            [DiagnosticNote.Suggest("put the cast in parentheses",
                new Replacement(cast.Span, $"({written})", Applicability.Safe))]));
        return cast;
    }

    // ---------------------------------------------------------------------
    // Primary (§6.2)
    // ---------------------------------------------------------------------

    private Expr ParsePrimary()
    {
        var cur = _buffer.Current;
        if (cur.TokenKind != TokenKind.LParen) _guardHead = false; // the guard's first primary is not a group
        switch (cur.TokenKind)
        {
            case TokenKind.IntLiteral:
            {
                var (value, suffix) = LiteralDecoder.DecodeInt(_sm.Slice(cur.Span), cur.Span, _de);
                _buffer.Advance();
                return new IntLiteralExpr(value, suffix, cur.Span);
            }
            case TokenKind.FloatLiteral:
            {
                var (value, suffix) = LiteralDecoder.DecodeFloat(_sm.Slice(cur.Span), cur.Span, _de);
                _buffer.Advance();
                return new FloatLiteralExpr(value, suffix, cur.Span);
            }
            case TokenKind.StringLiteral:
            {
                var value = LiteralDecoder.DecodeString(_sm.Slice(cur.Span), cur.Span, _de, _sm);
                _buffer.Advance();
                return new StringLiteralExpr(value, cur.Span);
            }
            case TokenKind.ByteStringLiteral:
            {
                var bytes = LiteralDecoder.DecodeBytes(_sm.Slice(cur.Span), cur.Span, _de);
                _buffer.Advance();
                return new ByteStringExpr(bytes, cur.Span);
            }
            case TokenKind.CharLiteral:
            {
                var value = LiteralDecoder.DecodeChar(_sm.Slice(cur.Span), cur.Span, _de);
                _buffer.Advance();
                return new CharLiteralExpr(value, cur.Span);
            }
            case TokenKind.True:
            case TokenKind.False:
                _buffer.Advance();
                return new BoolLiteralExpr(cur.TokenKind == TokenKind.True, cur.Span);
            case TokenKind.Null:
                _buffer.Advance();
                return new NullLiteralExpr(cur.Span);
            // '.5' where an operand begins: a float literal with nothing before its point (spec 01
            // §4.2 rule 1). Said once, and read as the float it means; after an operand '.5' is the
            // element of a tuple, which is no primary.
            case TokenKind.Dot when _buffer.Peek(1).TokenKind is TokenKind.IntLiteral or TokenKind.FloatLiteral
                                    && _buffer.Peek(1).Span.Start == cur.Span.End:
            {
                _buffer.Advance();
                var digits = _buffer.Advance();
                var span = Span.Union(cur.Span, digits.Span);
                var written = "0." + _sm.Slice(digits.Span).ToString();
                _de.Report(new Diagnostic("LYR-LEX0016", Severity.Error, span,
                    $"a float literal has digits on both sides of its '.': write '{written}'",
                    [DiagnosticNote.Suggest($"write '{written}'", new Replacement(new Span(cur.Span.File, cur.Span.Start, cur.Span.Start), "0", Applicability.Safe))]));
                var (value, suffix) = LiteralDecoder.DecodeFloat(written, span, _de);
                return new FloatLiteralExpr(value, suffix, span);
            }
            // '.Red', '.Num(3)', '.Rect { w = 1 }': a member of the type the position expects.
            // The call and the initializer take the same shapes as after a name.
            case TokenKind.Dot when _buffer.Peek(1).TokenKind == TokenKind.Identifier:
            {
                _buffer.Advance();
                var name = _buffer.Advance();
                var text = _sm.Slice(name.Span).ToString();
                var span = Span.Union(cur.Span, name.Span);
                if (_allowStructInit && _buffer.Check(TokenKind.LBrace) && InitializerBodyAhead(0))
                    return ParseStructInitFields([text], [], span, name.Span, implicitMember: true, [name.Span]);
                return new ImplicitMemberExpr(text, span) { NameSpan = name.Span };
            }
            case TokenKind.Identifier when AtContextual("unsafe") && _buffer.Peek(1).TokenKind == TokenKind.LBrace:
                return ParseUnsafeAsValue();
            case TokenKind.Identifier:
                // 'loop { … }' and 'outer: loop { … }' as an expression:
                // 'let found = loop { …; break x; };'. A call reads 'name:' as a named argument
                // before it gets here, so the labeled form is free.
                if (IsLoopAhead(0)) return ParseLoop(null, default);
                if (_buffer.Peek(1).TokenKind == TokenKind.Colon && IsLoopAhead(2))
                {
                    var labelTok = _buffer.Advance();
                    _buffer.Advance(); // ':'
                    var labelText = _sm.Slice(labelTok.Span).ToString();
                    _loopLabels.Add(labelText);
                    try { return ParseLoop(labelText, labelTok.Span); }
                    finally { _loopLabels.RemoveAt(_loopLabels.Count - 1); }
                }
                if (IsStructInitAhead()) return ParseStructInit();
                if (IsTypePathAhead()) return ParseTypePath();
                // 'x => …' — one parameter, no parentheses. Free: a name directly before '=>'
                // was a parse error everywhere but in a match arm, whose pattern is not parsed
                // here, and in a guard, which the flag excludes.
                if (!_inGuard && _buffer.Peek(1).TokenKind == TokenKind.FatArrow) return ParseBareLambda();
                // 'twice!(x)', 'retry!(3) { ... }', 'run! { ... }': the '!'
                // directly behind the name, before '(' or '{', is a macro's expansion site. With a
                // space, or before anything else, it is the unwrap postfix as ever: 'x! in xs',
                // 'x!.f()'. A call on an unwrapped value, 'x!(y)', was never written.
                if (_buffer.Peek(1) is { TokenKind: TokenKind.Exclamation } bang && bang.Span.Start == cur.Span.End
                    && _buffer.Peek(2).TokenKind is TokenKind.LParen or TokenKind.LBrace)
                    return ParseMacroCall();
                _buffer.Advance();
                return new IdentifierExpr(_sm.Slice(cur.Span).ToString(), cur.Span);
            case TokenKind.Quote:
                return ParseQuote();
            case TokenKind.Hash when _quoteDepth > 0 && _buffer.Peek(1).TokenKind == TokenKind.LBrace:
                return ParseSplice();
            case TokenKind.This:
                // 'this.gm<int>' with nothing to call: read as the path 'c.gm<int>' is, so the
                // checker refuses it as a member with type arguments and not as a comparison.
                if (_buffer.Peek(1).TokenKind == TokenKind.Dot && IsTypePathAhead()) return ParseTypePath();
                _buffer.Advance();
                return new ThisExpr(cur.Span);
            case TokenKind.AtIdentifier:
            {
                _buffer.Advance();
                var name = _sm.Slice(cur.Span).ToString();
                if (_buffer.Check(TokenKind.LParen))
                {
                    _buffer.Advance();
                    var args = ParseArguments(out _, out _, call: false);
                    var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close attribute arguments");
                    return new AtIdentifierExpr(name, args, Span.Union(cur.Span, close.Span));
                }
                return new AtIdentifierExpr(name, null, cur.Span);
            }
            case TokenKind.LBracket:
                return ParseArrayLit();
            case TokenKind.FStringStart:
                return ParseFString();
            case TokenKind.If:
                return ParseIfExpr();      // if expression, needs an else
            case TokenKind.Match:
                return ParseMatchExpr();
            case TokenKind.LParen:
                return ParseParenOrTupleOrLambda();
            case TokenKind.Continue or TokenKind.Break or TokenKind.Return:
                return ParseJumpAsBlock();
            default:
            {
                _de.Report("LYR-PAR0002", Severity.Error, cur.Span, $"expected an expression, got {Shown(cur)}");
                // Closing tokens are not consumed: they end the surrounding construct and serve
                // its recovery.
                if (cur.TokenKind is not (TokenKind.Eof or TokenKind.RParen or TokenKind.RBracket
                    or TokenKind.RBrace or TokenKind.Comma or TokenKind.Semicolon))
                    _buffer.Advance();
                return new ErrorExpr(cur.Span);
            }
        }
    }

    /// <summary>
    /// '(' introduces three forms: a lambda <c>(params) =&gt; body</c>, a tuple literal
    /// <c>(a, b)</c> or a parenthesized expression <c>(expr)</c>. Lambdas are recognised by looking
    /// ahead for a '=&gt;' after the matching ')'.
    /// </summary>
    private Expr ParseParenOrTupleOrLambda()
    {
        var atGuardHead = _guardHead;
        _guardHead = false;
        if (!atGuardHead && IsLambdaAhead()) return ParseLambda();

        var open = _buffer.Advance(); // '('
        var first = ParseSubExpr();

        if (_buffer.Check(TokenKind.Comma))
        {
            var elems = new List<Expr> { first };
            while (_buffer.Match(TokenKind.Comma))
            {
                if (_buffer.Check(TokenKind.RParen)) break; // tolerate a trailing comma
                elems.Add(ParseSubExpr());
            }
            var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close tuple literal");
            var span = Span.Union(open.Span, close.Span);
            if (elems.Count < 2) // one element is a grouping, not a tuple; no upper bound
                _de.Report("LYR-PAR0010", Severity.Error, span, "tuple literals need at least 2 elements");
            return new TupleLitExpr(elems.ToArray(), span);
        }

        var closing = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close parenthesized expression");
        _grouped[first] = Span.Union(open.Span, closing.Span);
        return first;
    }

    /// <summary>
    /// The parentheses around an expression, by the expression they hold. '(a + b)' IS the tree
    /// of 'a + b' — no node stands for the parentheses — so that node's span ends where 'b' ends.
    /// What is built ON it must not: '(a + b).abs()' begins at the '(', or its span cuts its own
    /// text in half — the text a failed 'assertEq' quotes ('1..5).sum()'), and what a diagnostic
    /// underlines. Every span the parser builds over an operand goes through <see cref="Whole"/>.
    ///
    /// <para>A table and not a node: a node for parentheses would stand between every walk and
    /// what it looks for, in the checker, the lowering and each tool, for the sake of a span.
    /// And not the operand's own span widened: 'x' in '(x)' is the name a rename edits.</para>
    /// </summary>
    private readonly Dictionary<Expr, Span> _grouped = new(ReferenceEqualityComparer.Instance);

    /// <summary>Every expression written in parentheses of its own, with the span of the outermost
    /// pair — what the formatter keeps of them.</summary>
    public IReadOnlyDictionary<Expr, Span> Grouped => _grouped;

    /// <summary>An operand as it is written: with its parentheses, where it has them.</summary>
    private Span Whole(Expr operand) => _grouped.TryGetValue(operand, out var written) ? written : operand.Span;

    /// <summary>While the type arguments of a call are read, where its callee begins.</summary>
    private Span? _calleeOfTypeArguments;

    /// <summary>What is added to a bad array length inside a call's type arguments: <c>a &lt; b[0]</c>
    /// before a later <c>&gt; (</c> is read as one (02 §7 rule 1), so say that and how to compare.
    /// Asked with the ']' current. The parentheses are offered where a ',' follows and the callee
    /// is compared with the first type argument itself.</summary>
    private DiagnosticNote[] ReadAsTypeArguments()
    {
        if (_calleeOfTypeArguments is not { } callee) return [];
        const string read = "'<' … '>' before '(' is read as the type arguments of a call";
        var bracket = _buffer.Current;
        if (bracket.TokenKind == TokenKind.RBracket && _buffer.Peek(1).TokenKind == TokenKind.Comma)
        {
            var comparison = Span.Union(callee, bracket.Span);
            var text = _sm.Slice(comparison).ToString();
            // behind an operator the parentheses would take too little: '(x + a < b)' is meant
            var before = _sm.Slice(new Span(callee.File, 0, callee.Start)).TrimEnd();
            if (before is [.., '(' or ',' or '[' or '{' or '='] && !text.Contains(',') && text.IndexOf('<') == text.LastIndexOf('<'))
                return [DiagnosticNote.Suggest($"{read}; to compare, put the comparison in parentheses",
                    new Replacement(comparison, $"({text})", Applicability.NeedsReview))];
        }
        return [DiagnosticNote.Help($"{read}; where '<' compares, put the comparison in parentheses")];
    }

    /// <summary>The span of a body that is an expression or a block.</summary>
    private Span End(Node body) => body is Expr expression ? Whole(expression) : body.Span;

    /// <summary>The arguments of a call that are written in parentheses of their own, each with
    /// the span that holds them — what '@callerExpr' quotes — or null where none is.</summary>
    private (Expr Argument, Span Written)[]? Parenthesized(Expr[] arguments)
    {
        List<(Expr, Span)>? found = null;
        foreach (var argument in arguments)
            if (_grouped.TryGetValue(argument, out var written)) (found ??= []).Add((argument, written));
        return found?.ToArray();
    }

    private ArrayLitExpr ParseArrayLit()
    {
        var open = _buffer.Advance(); // '['
        var elems = new List<Expr>();
        if (!_buffer.Check(TokenKind.RBracket))
        {
            while (true)
            {
                elems.Add(ParseSubExpr());
                if (!_buffer.Match(TokenKind.Comma)) break;
                if (_buffer.Check(TokenKind.RBracket)) break; // trailing comma
            }
        }
        var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close array literal");
        return new ArrayLitExpr(elems.ToArray(), Span.Union(open.Span, close.Span));
    }

    /// <param name="names">The name each argument was written with, or <c>null</c> for every
    /// positional one — and <c>null</c> as a whole when none was named.</param>
    /// <param name="spreads">The arguments with <c>...</c> behind them, <c>f(xs...)</c>,
    /// each with where its dots stand — noted wherever they stand: that a call
    /// spreads one argument, the rest, is the checker's to say, once, where it knows the
    /// parameters.</param>
    /// <param name="call">Whether these are a call's arguments: an attribute's are no call,
    /// and dots there are not read.</param>
    private Expr[] ParseArguments(out string?[]? names, out (Expr Argument, Span Dots)[]? spreads, bool call = true)
    {
        var args = new List<Expr>();
        List<string?>? written = null;
        List<(Expr Argument, Span Dots)>? spread = null;
        names = null;
        spreads = null;
        if (_buffer.Check(TokenKind.RParen)) return args.ToArray();
        while (true)
        {
            // 'host: "h"' — an argument by its parameter's name: ':' after an
            // identifier opens nothing else inside a call's parentheses.
            string? name = null;
            if (_buffer.Check(TokenKind.Identifier) && _buffer.Peek(1).TokenKind == TokenKind.Colon)
            {
                name = _sm.Slice(_buffer.Advance().Span).ToString();
                _buffer.Advance();
            }
            // '&x': the place x for a place parameter. The mark covers the whole
            // argument, as 'try' covers everything to its right; whether what it covers is a place
            // is the checker's question.
            var marked = _buffer.Check(TokenKind.Amp);
            var markSpan = _buffer.Current.Span;
            if (marked) _buffer.Advance();
            var argument = ParseSubExpr();
            args.Add(marked ? new UnaryExpr(UnaryOp.Place, argument, Span.Union(markSpan, Whole(argument))) : argument);
            if (name is not null) written ??= new List<string?>(Enumerable.Repeat<string?>(null, args.Count - 1));
            written?.Add(name);
            // 'xs...': this argument is spread over the variadic parameter.
            if (call && _buffer.Check(TokenKind.DotDotDot))
                (spread ??= new()).Add((args[^1], _buffer.Advance().Span));
            if (!_buffer.Match(TokenKind.Comma)) break;
            if (_buffer.Check(TokenKind.RParen)) break; // trailing comma
        }
        names = written?.ToArray();
        spreads = spread?.ToArray();
        return args.ToArray();
    }

    /// <summary>
    /// What stands between <c>[</c> and <c>]</c>: an index, or a range that takes a view of the
    /// indexed value — <c>a..b</c>, <c>a..=b</c>, <c>..b</c>, <c>a..</c>, <c>..</c>,
    /// with either bound left open. A closed range arrives as the ordinary range node and is
    /// re-read here as the view it is in this position.
    /// </summary>
    private Expr ParseIndexElement()
    {
        if (_buffer.Current.TokenKind is TokenKind.DotDot or TokenKind.DotDotEqual)
        {
            var opTok = _buffer.Advance();
            var inclusive = opTok.TokenKind == TokenKind.DotDotEqual;
            if (_buffer.Check(TokenKind.RBracket)) return new SliceRangeExpr(null, null, inclusive, opTok.Span);
            var high = ParseSubExpr();
            return new SliceRangeExpr(null, high, inclusive, Span.Union(opTok.Span, Whole(high)));
        }
        var index = ParseSubExpr();
        return index is RangeExpr r ? new SliceRangeExpr(r.Low, r.High, r.IsInclusive, r.Span) : index;
    }

    /// <summary>
    /// Parses an expression inside a delimiter (parenthesis, argument, index, array, hole): a
    /// struct initializer is always allowed there, whatever the ambient flag says outside.
    /// </summary>
    private Expr ParseSubExpr(int minBindingPower = 0)
    {
        var saved = _allowStructInit;
        var savedGuard = _inGuard;
        _allowStructInit = true;
        _inGuard = false; // a delimiter ends the guard's '=>' ambiguity
        var expr = ParseExpr(minBindingPower);
        _allowStructInit = saved;
        _inGuard = savedGuard;
        return expr;
    }

    // Lookahead from an identifier: is this a struct initializer 'TypePath { … }'? Only when
    // allowed and a '{' follows the type path directly, dotted and generic paths included. The '<'
    // counts as a type argument list only when it closes balanced and a '{' follows; otherwise it
    // is a comparison (a < b).
    private bool IsStructInitAhead()
    {
        if (!_allowStructInit) return false;
        var i = 1; // past the current identifier
        while (_buffer.Peek(i).TokenKind == TokenKind.Dot
               && _buffer.Peek(i + 1).TokenKind == TokenKind.Identifier)
            i += 2;
        var withArguments = false;
        if (_buffer.Peek(i).TokenKind == TokenKind.Less)
        {
            i = SkipTypeArgs(i);
            if (i < 0) return false;
            withArguments = true;

            // One more segment may follow the arguments: in 'Ev<int>.Hit { … }' the arguments
            // belong to the enum and the variant hangs off the back. Without this line a struct
            // variant of a generic enum cannot be written.
            if (_buffer.Peek(i).TokenKind == TokenKind.Dot
                && _buffer.Peek(i + 1).TokenKind == TokenKind.Identifier)
                i += 2;
        }
        // The body decides the rest. After type arguments one name alone is the shorthand too,
        // 'Box<int> { v }': nothing with arguments takes a trailing block.
        return _buffer.Peek(i).TokenKind == TokenKind.LBrace
            && (InitializerBodyAhead(i) || InfoInitializerAhead(i) || withArguments && _buffer.Peek(i + 1).TokenKind == TokenKind.Identifier
                && _buffer.Peek(i + 2).TokenKind == TokenKind.RBrace);
    }

    /// <summary>
    /// The braces of an initializer where none may stand (§6.8), read past with one message. In a
    /// block's last place the initializer is the block's value, which parentheses say; elsewhere
    /// it is a value nobody takes, or a trailing block that lost its ';'.
    /// </summary>
    private ErrorExpr ParseRefusedInitializer(Expr named)
    {
        var open = _buffer.Current;
        var name = _sm.Slice(named.Span).ToString();
        var field = _buffer.Peek(1).TokenKind == TokenKind.Identifier ? _sm.Slice(_buffer.Peek(1).Span).ToString() : null;
        var behind = AfterGroup(0);
        var last = open;
        var tail = behind >= 0 && _buffer.Peek(behind).TokenKind == TokenKind.RBrace;
        var span = Span.Union(named.Span, open.Span);
        if (behind < 0) { while (!_buffer.AtEnd) last = _buffer.Advance(); }
        else { for (var k = 0; k < behind; k++) last = _buffer.Advance(); }

        var whole = Span.Union(named.Span, last.Span);
        DiagnosticNote[] notes = tail && field is not null
            ? [DiagnosticNote.Suggest("in parentheses it is the block's value",
                new Replacement(whole, $"({_sm.Slice(whole).ToString()})", Applicability.NeedsReview))]
            : [DiagnosticNote.Help(field is null
                ? $"a call with a trailing block holds a statement: '{name} {{ …; }}'"
                : $"if '{name}' is called with a trailing block, the block's assignment ends with ';': '{name} {{ {field} = …; }}'")];
        _de.Report(new Diagnostic("LYR-PAR0055", Severity.Error, span, tail && field is not null
            ? $"'{name} {{ … }}' reads as an initializer, and an initializer begins no statement — write '({name} {{ … }})'"
            : $"'{name} {{ … }}' reads as an initializer, and an initializer begins no statement — its value would be dropped",
            notes));
        return new ErrorExpr(whole);
    }

    private void ReportTryBlock(Span keyword, string spelled) =>
        _de.Report("LYR-PAR0002", Severity.Error, keyword,
            $"'{spelled}' takes an expression, and a block is none — write '{spelled}' before each call in it",
            DiagnosticNote.Help("a 'try { … } catch (e) { … }' statement handles the errors of a whole block"));

    /// <summary>Whether the braces <paramref name="open"/> tokens ahead hold a list of fields: more
    /// than one, separated by ',' — which no trailing block writes before a ';' or a '=&gt;'.</summary>
    private bool FieldListAhead(int open)
    {
        if (!InitializerBodyAhead(open)) return false;
        var depth = 0;
        for (var i = open + 1; ; i++)
        {
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace:
                    depth++;
                    break;
                case TokenKind.RParen or TokenKind.RBracket:
                    depth--;
                    break;
                case TokenKind.RBrace when depth > 0:
                    depth--;
                    break;
                case TokenKind.Comma when depth == 0:
                    return true;
                case TokenKind.RBrace or TokenKind.Semicolon or TokenKind.FatArrow or TokenKind.Eof:
                    return false;
            }
        }
    }

    /// <summary>
    /// Is the brace <paramref name="open"/> tokens ahead an INITIALIZER's body and not a trailing
    /// block's? An initializer holds nothing, or 'name = value, …'; a block that holds anything
    /// else is a trailing lambda ('run { 7 }', 'xs.map { it * 2 }').
    ///
    /// <para>'name = value' alone does not tell them apart: a block may begin with an assignment,
    /// 'run { total = 5; … }'. What ENDS the value does: a ';' makes
    /// it a statement and the brace a block's; a ',' or the closing brace makes it a field. A
    /// token scan over the first value, as the other lookaheads are.</para>
    /// </summary>
    private bool InitializerBodyAhead(int open)
    {
        var after = _buffer.Peek(open + 1).TokenKind;
        if (after == TokenKind.RBrace) return true;
        if (after != TokenKind.Identifier) return false;

        // 'S { v, w }', 'S { v, w = 2 }': names before a ',' are an initializer's
        // shorthand — unless a '=>' follows them, the parameters of a trailing block
        // ('{ acc, x => … }'). One name alone, 'S { v }', stays a trailing block's
        // here: whether 'S' is a type that makes it the shorthand is the sema's to say.
        if (_buffer.Peek(open + 2).TokenKind == TokenKind.Comma)
        {
            var at = open + 1;
            while (_buffer.Peek(at).TokenKind == TokenKind.Identifier && _buffer.Peek(at + 1).TokenKind == TokenKind.Comma)
                at += 2;
            return _buffer.Peek(at).TokenKind == TokenKind.RBrace
                || _buffer.Peek(at).TokenKind == TokenKind.Identifier
                    && _buffer.Peek(at + 1).TokenKind is TokenKind.RBrace or TokenKind.Equal;
        }
        // 'S { x: 1 }' is an initializer written with a type's ':' — not a label, which a loop follows
        var colon = _buffer.Peek(open + 2).TokenKind == TokenKind.Colon
                    && _buffer.Peek(open + 3).TokenKind is not (TokenKind.While or TokenKind.Do or TokenKind.For) && !IsLoopAhead(open + 3);
        if (_buffer.Peek(open + 2).TokenKind != TokenKind.Equal && !colon) return false;
        var depth = 0;
        for (var i = open + 3; ; i++)
        {
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace:
                    depth++;
                    break;
                case TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace:
                    if (depth-- == 0) return true; // the body's own '}': one field
                    break;
                case TokenKind.Comma when depth == 0:
                    return true;
                case TokenKind.Semicolon when depth == 0:
                    return false;
                case TokenKind.Eof:
                    return true;
            }
        }
    }

    /// <summary>
    /// Lookahead from an identifier: is this a type path WITH arguments in value position, that is
    /// segments joined by <c>.</c>, then <c>&lt;…&gt;</c>, then a <c>.</c> directly after — or the
    /// end of the expression, which makes it an instantiated generic function as a value,
    /// <c>map(xs, ident&lt;int&gt;)</c>?
    ///
    /// <para>Without arguments the <c>&lt;</c> is no type path: <c>P.neu()</c> is an ordinary
    /// identifier whose symbol happens to be a type and does not need this route. Hence there is NO
    /// optional <c>&lt;</c> here, unlike in <see cref="IsStructInitAhead"/>.</para>
    ///
    /// <para>The rule costs no ambiguity: a <c>.</c> after a comparison chain
    /// (<c>a &lt; b &gt; .c</c>) is not a valid expression anyway, and neither is one that ends
    /// right after its <c>&gt;</c> (<c>f(a &lt; b, c &gt;)</c>). A call, <c>f&lt;int&gt;(x)</c>,
    /// is not this route either: the postfix loop reads its arguments.</para>
    /// </summary>
    private bool IsTypePathAhead()
    {
        var i = 1; // past the current identifier
        while (_buffer.Peek(i).TokenKind == TokenKind.Dot
               && _buffer.Peek(i + 1).TokenKind == TokenKind.Identifier)
            i += 2;

        if (_buffer.Peek(i).TokenKind != TokenKind.Less) return false;

        i = SkipTypeArgs(i);
        return i >= 0 && _buffer.Peek(i).TokenKind is TokenKind.Dot
            or TokenKind.RParen or TokenKind.Comma or TokenKind.Semicolon
            or TokenKind.RBracket or TokenKind.RBrace or TokenKind.Eof;
    }

    private Expr ParseTypePath()
    {
        var first = _buffer.Advance(); // first IDENT
        var path = new List<string> { _sm.Slice(first.Span).ToString() };
        var nameSpan = first.Span;

        // The lookahead guaranteed '(IDENT or this) (. IDENT)* <', so the loop ends at the '<'.
        while (_buffer.Match(TokenKind.Dot))
        {
            var segment = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                $"expected type name, got {Shown(_buffer.Current)}");
            path.Add(_sm.Slice(segment.Span).ToString());
            nameSpan = segment.Span;
        }

        var typeArgs = ParseTypeArguments(out var close);
        return new TypePathExpr(path.ToArray(), typeArgs, Span.Union(first.Span, close))
            { NameSpan = nameSpan };
    }

    // Skips a balanced type argument group starting at Peek(start)=='<' (depth over '<' and '>',
    // '>>' closes two). Returns the index past the closing '>', or -1 when it is unbalanced or a
    // non-type-like token appears, in which case the '<' was a comparison.
    /// <summary>Whether the string literal at <paramref name="offset"/> is the ABI of a C
    /// function's type, <c>extern "C" fn(…)</c>: the one literal a type holds.</summary>
    private bool IsExternAbiAt(int offset) =>
        offset > 0 && _buffer.Peek(offset - 1).TokenKind == TokenKind.Identifier
                   && _sm.Slice(_buffer.Peek(offset - 1).Span) is "extern"
                   && _buffer.Peek(offset + 1).TokenKind == TokenKind.Fn;

    /// <summary>Whether the number at <paramref name="offset"/> stands whole between the
    /// separators of an argument list, as the value in <c>Vec&lt;float32, 8&gt;</c>.</summary>
    private bool IsValueArgumentAt(int offset) =>
        _buffer.Peek(offset - 1).TokenKind is TokenKind.Less or TokenKind.Comma
        && _buffer.Peek(offset + 1).TokenKind is TokenKind.Greater or TokenKind.Shr or TokenKind.Comma;

    /// <summary>Whether the number at <paramref name="offset"/> is the length of an inline array,
    /// as in <c>read&lt;int[4]&gt;()</c>: in brackets behind the end of a type.</summary>
    private bool IsArrayLengthAt(int offset) =>
        offset > 1 && _buffer.Peek(offset - 1).TokenKind == TokenKind.LBracket
        && _buffer.Peek(offset + 1).TokenKind == TokenKind.RBracket
        && _buffer.Peek(offset - 2).TokenKind is TokenKind.Identifier or TokenKind.Greater or TokenKind.Shr
            or TokenKind.RBracket or TokenKind.RParen;

    private int SkipTypeArgs(int start)
    {
        var depth = 0;
        var open = new OpenBrackets();
        for (var i = start; ; i++)
        {
            if (!open.Count(_buffer.Peek(i).TokenKind)) return -1;
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.Less: depth++; break;
                case TokenKind.Greater: depth--; break;
                case TokenKind.Shr: depth -= 2; break;
                case TokenKind.Identifier or TokenKind.Dot or TokenKind.Comma
                    or TokenKind.LBracket or TokenKind.RBracket or TokenKind.Question
                    or TokenKind.LParen or TokenKind.RParen or TokenKind.Fn or TokenKind.Arrow:
                    break; // type-like, depth unchanged
                // a value argument stands whole between the separators: 'Vec<float32, 8>'
                case TokenKind.IntLiteral when IsValueArgumentAt(i) || IsArrayLengthAt(i):
                    break;
                case TokenKind.StringLiteral when IsExternAbiAt(i):
                    break; // the ABI of 'extern "C" fn(…)'
                case TokenKind.Star or TokenKind.Mut or TokenKind.QuestionQuestion when IsTypeMarkAt(i):
                    break;
                // 'Slice<mut T>'; 'mut' is no expression, so no comparison reads this way
                case TokenKind.Mut when _buffer.Peek(i - 1).TokenKind == TokenKind.Less:
                    break;
                default: return -1; // ';', '{', a literal or an operator is no type argument
            }
            if (depth == 0) return open.None ? i + 1 : -1; // closed cleanly
            if (depth < 0) return -1;      // over-closed
        }
    }

    private Expr ParseStructInit()
    {
        var first = _buffer.Advance(); // first IDENT
        var path = new List<string> { _sm.Slice(first.Span).ToString() };
        var nameSpan = first.Span;
        var pathSpans = new List<Span> { first.Span };
        while (_buffer.Match(TokenKind.Dot))
        {
            var segment = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                $"expected type name, got {Shown(_buffer.Current)}");
            path.Add(_sm.Slice(segment.Span).ToString());
            pathSpans.Add(segment.Span);
            nameSpan = segment.Span;
        }

        TypeNode[] typeArgs = [];
        if (_buffer.Check(TokenKind.Less))
        {
            typeArgs = ParseTypeArguments(out _);

            // 'Ev<int>.Hit { … }': the variant stands BEHIND the enum's arguments.
            while (_buffer.Match(TokenKind.Dot))
            {
                var variant = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                    $"expected variant name, got {Shown(_buffer.Current)}");
                path.Add(_sm.Slice(variant.Span).ToString());
                pathSpans.Add(variant.Span);
                nameSpan = variant.Span;
            }
        }

        return ParseStructInitFields(path, typeArgs, first.Span, nameSpan, implicitMember: false, [.. pathSpans]);
    }

    /// <summary>The <c>{ field = value, … }</c> of an initializer, after its name.</summary>
    private Expr ParseStructInitFields(List<string> path, TypeNode[] typeArgs, Span start, Span nameSpan, bool implicitMember, Span[] pathSpans)
    {
        var (fields, rounds, end) = ParseInitItems();
        return new StructInitExpr(path.ToArray(), typeArgs, fields, Span.Union(start, end))
            { NameSpan = nameSpan, IsImplicit = implicitMember, Rounds = rounds, PathSpans = pathSpans };
    }

    /// <summary>The body of an initializer, from its '{' to its '}': named fields, and in Lyric 5
    /// the items over infos — '[f] = e' the field the round's variable names, and
    /// 'comptime for (f in fields&lt;T&gt;()) [f] = e' one such item per round.</summary>
    private (StructInitField[] Fields, StructInitRound[] Rounds, Span End) ParseInitItems()
    {
        _buffer.Advance(); // '{', guaranteed by the caller's lookahead
        var fields = new List<StructInitField>();
        var rounds = new List<StructInitRound>();
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            if (_buffer.Check(TokenKind.LBracket))
            {
                fields.Add(ParseInfoItem());
                if (!_buffer.Match(TokenKind.Comma)) break;
                continue;
            }
            if (_buffer.Check(TokenKind.Comptime) && _buffer.Peek(1).TokenKind == TokenKind.For)
            {
                var kw = _buffer.Advance();
                _buffer.Advance(); // for
                _buffer.Expect(TokenKind.LParen, "LYR-PAR0003", "expected '(' after 'comptime for'");
                var variable = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0003", "expected the round's variable");
                _buffer.Expect(TokenKind.In, "LYR-PAR0003", "expected 'in'");
                var iterable = ParseExpr(0);
                _buffer.Expect(TokenKind.RParen, "LYR-PAR0003", "expected ')' after what the rounds walk");
                if (!_buffer.Check(TokenKind.LBracket))
                    _de.Report("LYR-PAR0062", Severity.Error, _buffer.Current.Span,
                        "a 'comptime for' in an initializer sets one field per round: '[f] = e' follows it");
                var item = _buffer.Check(TokenKind.LBracket) ? ParseInfoItem()
                    : new StructInitField("", ParseSubExpr(), _buffer.Current.Span) { NameSpan = _buffer.Current.Span };
                rounds.Add(new StructInitRound(_sm.Slice(variable.Span).ToString(), new ComptimeExpr(iterable, iterable.Span), item,
                    Span.Union(kw.Span, item.Span)) { VariableSpan = variable.Span });
                if (!_buffer.Match(TokenKind.Comma)) break;
                continue;
            }
            var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026",
                $"expected field name, got {Shown(_buffer.Current)}");
            var fieldName = _sm.Slice(nameTok.Span).ToString();
            // 'S { v, w }': a name alone is 'v = v', the field from the binding of its name.
            if (nameTok.TokenKind == TokenKind.Identifier && _buffer.Current.TokenKind is TokenKind.Comma or TokenKind.RBrace)
            {
                fields.Add(new StructInitField(fieldName, new IdentifierExpr(fieldName, nameTok.Span), nameTok.Span)
                    { NameSpan = nameTok.Span, IsShorthand = true });
                if (!_buffer.Match(TokenKind.Comma)) break;
                continue;
            }
            ExpectInitializerEqual(nameTok.Span, "expected '=' in struct initializer (':' is only for types)");
            var value = ParseSubExpr();
            fields.Add(new StructInitField(fieldName, value,
                Span.Union(nameTok.Span, Whole(value))) { NameSpan = nameTok.Span });
            if (!_buffer.Match(TokenKind.Comma)) break;
        }
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close struct initializer");
        return (fields.ToArray(), rounds.ToArray(), close.Span);
    }

    private void ExpectInitializerEqual(Span beforeSpan, string message)
    {
        if (_buffer.Check(TokenKind.Colon))
        {
            var colon = _buffer.Advance();
            _de.Report(new Diagnostic("LYR-PAR0037", Severity.Error, colon.Span, message,
                [DiagnosticNote.Suggest("write '='", ReplaceColonWithEquals(colon.Span))]));
            return;
        }
        if (_buffer.Match(TokenKind.Equal)) return;

        var cur = _buffer.Current;
        DiagnosticNote[]? notes = cur.TokenKind is not (TokenKind.RBrace or TokenKind.Comma or TokenKind.Semicolon or TokenKind.Eof)
            && beforeSpan.File == cur.Span.File && beforeSpan.End <= cur.Span.Start
            ? [DiagnosticNote.Suggest("write '='", new Replacement(new Span(beforeSpan.File, beforeSpan.End, cur.Span.Start), " = ", Applicability.Safe))]
            : null;
        _de.Report(new Diagnostic("LYR-PAR0037", Severity.Error, cur.Span, message, notes));
    }

    private Replacement ReplaceColonWithEquals(Span colon)
    {
        var text = _sm.GetText(colon.File);
        var hasBefore = colon.Start > 0 && text[colon.Start - 1] is ' ' or '\t';
        var hasAfter = colon.End < text.Length && text[colon.End] is ' ' or '\t' or '\r' or '\n';
        var replacement = (hasBefore ? "" : " ") + "=" + (hasAfter ? "" : " ");
        return new Replacement(colon, replacement, Applicability.Safe);
    }

    /// <summary>
    /// 'continue', 'break' or 'return' where an expression stands — a match arm, a branch of an
    /// 'if' expression: a statement, said with the block it belongs in, and read as that block,
    /// '{ continue; }', so what follows is checked as usual.
    /// </summary>
    private Expr ParseJumpAsBlock()
    {
        var kw = _buffer.Advance();
        Stmt jump;
        var end = kw.Span;
        // what ends the arm or the branch ends the jump too: it takes a label or a value only
        // where one follows
        bool AtEnd() => _buffer.Current.TokenKind is TokenKind.Comma or TokenKind.RBrace or TokenKind.RParen
            or TokenKind.RBracket or TokenKind.Semicolon or TokenKind.Else or TokenKind.Eof;
        switch (kw.TokenKind)
        {
            case TokenKind.Continue:
            {
                string? label = null;
                Span labelSpan = default;
                if (_buffer.Check(TokenKind.Identifier))
                {
                    var tok = _buffer.Advance();
                    (label, labelSpan, end) = (_sm.Slice(tok.Span).ToString(), tok.Span, tok.Span);
                }
                jump = new ContinueStmt(Span.Union(kw.Span, end)) { Label = label, LabelSpan = labelSpan };
                break;
            }
            case TokenKind.Break:
            {
                string? label = null;
                Span labelSpan = default;
                if (_buffer.Check(TokenKind.Identifier) && _loopLabels.Contains(_sm.Slice(_buffer.Current.Span).ToString()))
                {
                    var tok = _buffer.Advance();
                    (label, labelSpan, end) = (_sm.Slice(tok.Span).ToString(), tok.Span, tok.Span);
                }
                Expr? value = AtEnd() ? null : ParseExpr(0);
                if (value is not null) end = Whole(value);
                jump = new BreakStmt(Span.Union(kw.Span, end)) { Label = label, LabelSpan = labelSpan, Value = value };
                break;
            }
            default:
            {
                Expr? value = AtEnd() ? null : ParseExpr(0);
                if (value is not null) end = Whole(value);
                jump = new ReturnStmt(value, Span.Union(kw.Span, end));
                break;
            }
        }
        var span = Span.Union(kw.Span, end);
        var written = _sm.Slice(span).ToString();
        var word = _sm.Slice(kw.Span).ToString();
        _de.Report(new Diagnostic("LYR-PAR0065", Severity.Error, span,
            $"'{word}' is a statement — where a value stands it goes in a block, '{{ {written}; }}'",
            [DiagnosticNote.Suggest("write it as a block", new Replacement(span, $"{{ {written}; }}", Applicability.Safe))]));
        return new BlockExpr(new Block([jump], span), span);
    }

    /// <summary>
    /// 'unsafe { … }' where a value stands: a statement, with no value. Said once, at the word —
    /// read as a name, it was an unknown identifier with a trailing lambda, and its block's memory
    /// operations each said they wanted an 'unsafe' block. The block is read and dropped; the
    /// value is an error, so what binds it says nothing more.
    /// </summary>
    private Expr ParseUnsafeAsValue()
    {
        // read as a value block, so a value at its end, as written here, is no missing ';'
        var word = _buffer.Advance().Span;
        var block = ParseValueBlock();
        _de.Report("LYR-PAR0067", Severity.Error, word,
            "'unsafe { … }' is a statement and gives no value — declare the variable before it and assign it inside, 'var p: T; unsafe { p = …; }'");
        return new ErrorExpr(Span.Union(word, block.Span));
    }

    /// <summary>'[f] = e': the field the info names, and its value.</summary>
    private StructInitField ParseInfoItem()
    {
        var open = _buffer.Advance(); // '['
        var info = ParseExpr(0);
        var closeBracket = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0003", "expected ']' after the field's info");
        ExpectInitializerEqual(closeBracket.Span, "expected '=' after '[f]' in the initializer");
        var value = ParseSubExpr();
        return new StructInitField("", value, Span.Union(open.Span, Whole(value))) { NameSpan = Span.Union(open.Span, Whole(info)), Info = info };
    }

    /// <summary>Is the '{' at <paramref name="open"/> an initializer over infos: '{ [', '{ comptime
    /// for', or '{ }'? A block after 'if (e.[v])' begins with a statement, which none of these is —
    /// a 'comptime for' statement there is the one collision, and parentheses around the condition
    /// settle it.</summary>
    private bool InfoInitializerAhead(int open) =>
        _buffer.Peek(open).TokenKind == TokenKind.LBrace
        && (_buffer.Peek(open + 1).TokenKind is TokenKind.LBracket or TokenKind.RBrace
            || _buffer.Peek(open + 1).TokenKind == TokenKind.Comptime && _buffer.Peek(open + 2).TokenKind == TokenKind.For);

    // ---------------------------------------------------------------------
    // f-strings. The lexer already yields the sub-tokens; this only assembles them:
    // FStringStart { Chunk | InterpStart Expr [FormatSpec] InterpEnd } FStringEnd.
    // ---------------------------------------------------------------------

    private InterpolatedStringExpr ParseFString()
    {
        var start = _buffer.Advance(); // FStringStart
        var segments = new List<InterpSegment>();
        var end = start;

        while (true)
        {
            var t = _buffer.Current;
            if (t.TokenKind == TokenKind.FStringChunk)
            {
                _buffer.Advance();
                segments.Add(new InterpText(_sm.Slice(t.Span).ToString(), t.Span)); // raw, escapes stay as they are
                continue;
            }
            if (t.TokenKind == TokenKind.FStringInterpStart)
            {
                _buffer.Advance();
                var expr = ParseSubExpr();
                string? formatSpec = null;
                if (_buffer.Check(TokenKind.FStringFormatSpec))
                    formatSpec = _sm.Slice(_buffer.Advance().Span).ToString();
                if (!_buffer.Check(TokenKind.FStringInterpEnd))
                {
                    // what is left of the hole is the one mistake: skipped to its end, not parsed on
                    _de.Report("LYR-PAR0014", Severity.Error, _buffer.Current.Span, "expected '}' to close interpolation");
                    while (!_buffer.Check(TokenKind.FStringInterpEnd) && !_buffer.Check(TokenKind.FStringEnd) && !_buffer.Check(TokenKind.Eof))
                        _buffer.Advance();
                }
                var interpEnd = !_buffer.Check(TokenKind.FStringInterpEnd) ? _buffer.Current
                    : _buffer.Expect(TokenKind.FStringInterpEnd, "LYR-PAR0014", "expected '}' to close interpolation");
                segments.Add(new InterpHole(expr, formatSpec, Span.Union(t.Span, interpEnd.Span)));
                continue;
            }
            if (t.TokenKind == TokenKind.FStringEnd)
            {
                end = _buffer.Advance();
                break;
            }
            // EOF or something unexpected: the lexer already reported the unterminated f-string.
            end = t;
            break;
        }

        var whole = Span.Union(start.Span, end.Span);
        return new InterpolatedStringExpr(DecodeTexts(segments, _sm.Slice(start.Span).ToString(), whole), whole);
    }

    /// <summary>
    /// The value of every text of an f-string, from its start token's form: <c>fr"</c>
    /// resolves no escape, <c>f"""</c> takes the lines' indentation off as a multi-line string does
    /// — over the texts as one, a hole standing for what it holds, so a line that begins with
    /// a hole is indented like any other.
    /// </summary>
    private InterpSegment[] DecodeTexts(List<InterpSegment> segments, string opening, Span whole)
    {
        var raw = opening.StartsWith("fr", StringComparison.Ordinal);
        var triple = opening.EndsWith("\"\"\"", StringComparison.Ordinal);
        string Fold(string text) => text.Replace("{{", "{").Replace("}}", "}");
        if (!triple)
            return segments.Select(s => s is InterpText t ? t with { Value = raw ? Fold(t.Text) : Escapes.Resolve(Fold(t.Text)) } : s).ToArray();

        // A hole stands as '\0', which no text holds — the lexer ends a source at it.
        var joined = string.Concat(segments.Select(s => s is InterpText t ? t.Text : "\0"));
        var pieces = LiteralDecoder.Dedent(joined, whole, _de, _sm).Split('\0');
        var decoded = new List<InterpSegment>(segments.Count);
        var at = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i] is InterpText text)
            {
                var piece = at < pieces.Length ? pieces[at] : "";
                decoded.Add(text with { Value = raw ? Fold(piece) : Escapes.Resolve(Fold(piece)) });
            }
            else
            {
                // A hole ends the piece before it, written or not.
                decoded.Add(segments[i]);
                at++;
            }
        }
        return decoded.ToArray();
    }

    // ---------------------------------------------------------------------
    // Lambdas.
    // ---------------------------------------------------------------------

    private LambdaExpr ParseLambda()
    {
        var open = _buffer.Advance(); // '('
        var parameters = new List<LambdaParam>();
        if (!_buffer.Check(TokenKind.RParen))
        {
            while (true)
            {
                // '((k, v)) => …': a parenthesis where a name stands opens an irrefutable
                // pattern over the parameter. The outer pair is still the parameter list, so
                // '(k, v) => …' keeps its two parameters.
                // '&n': the parameter takes a place, the mark at
                // its start as on a declaration's. Read before a pattern is looked for: before
                // one it is refused there, and the pattern is read on as the parameter it is.
                var isKept = LambdaKeepMark();
                var mark = LambdaPlaceMark();
                if (_buffer.Check(TokenKind.LParen))
                {
                    var patternStart = new Span(_buffer.Current.Span.File,
                        _buffer.Current.Span.Start, _buffer.Current.Span.Start); // no name
                    var pattern = ParseTuplePattern();
                    TypeNode? patternType = null;
                    if (_buffer.Match(TokenKind.Colon)) patternType = ParseType();
                    var span = patternType is null ? pattern.Span : Span.Union(pattern.Span, patternType.Span);
                    parameters.Add(new LambdaParam("_", patternType, span)
                        { NameSpan = patternStart, Pattern = pattern });
                }
                else
                {
                    var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0013",
                        $"expected lambda parameter name, got {Shown(_buffer.Current)}");
                    TypeNode? type = null;
                    if (_buffer.Match(TokenKind.Colon)) type = ParseType();
                    var pstart = mark ?? nameTok.Span;
                    var pspan = type is null ? Span.Union(pstart, nameTok.Span) : Span.Union(pstart, type.Span);
                    parameters.Add(new LambdaParam(_sm.Slice(nameTok.Span).ToString(), type, pspan)
                        { NameSpan = nameTok.Span, IsPlace = mark is not null, IsKept = isKept });
                }
                if (!_buffer.Match(TokenKind.Comma)) break;
                if (_buffer.Check(TokenKind.RParen)) break; // trailing comma
            }
        }
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after lambda parameters");

        // A return type, and after it the lambda's own set — read as a declaration's
        // clause is, so the return type does not take it.
        TypeNode? returnType = null;
        ThrowsClause? throws = null;
        var grouped = false;
        if (_buffer.Match(TokenKind.Colon))
        {
            _groupedType = null;
            returnType = ParseType(allowThrows: false);
            grouped = ReferenceEquals(_groupedType, returnType);
            if (AtContextual("throws")) throws = ParseThrowsTypes(_buffer.Advance().Span);
        }

        _buffer.Expect(TokenKind.FatArrow, "LYR-PAR0012",
            $"expected '=>' in lambda, got {Shown(_buffer.Current)}");

        // Body: an expression or a block, '=> expr' or '=> { ... }'. The block is a value block:
        // its tail is the lambda's result, like 'return tail;' at its end.
        Node body = OutsideLoops<Node>(() => _buffer.Check(TokenKind.LBrace) ? ParseBlock(valueBlock: true) : ParseExpr(0));
        return new LambdaExpr(parameters.ToArray(), returnType, body, Span.Union(open.Span, End(body)))
            { Throws = throws, ReturnGrouped = grouped };
    }

    /// <summary><c>x =&gt; body</c>: one parameter without parentheses and without an annotation —
    /// the type comes from the context, as it does for '(x) => body'.</summary>
    private LambdaExpr ParseBareLambda()
    {
        var nameTok = _buffer.Advance();
        _buffer.Advance(); // '=>', checked by the caller
        var parameter = new LambdaParam(_sm.Slice(nameTok.Span).ToString(), null, nameTok.Span)
            { NameSpan = nameTok.Span };
        // The block is a value block, as the parenthesized form's is: 'x => { …; v }'.
        Node body = OutsideLoops<Node>(() => _buffer.Check(TokenKind.LBrace) ? ParseBlock(valueBlock: true) : ParseExpr(0));
        return new LambdaExpr([parameter], null, body, Span.Union(nameTok.Span, End(body)))
            { Form = LambdaForm.Bare };
    }

    /// <summary>Is the '{' at the cursor a trailing lambda after <paramref name="operand"/>?
    ///
    /// <para>Only after a name, a member or a call — the three things a call can be made of. A
    /// STRUCT INITIALIZER never reaches this point: <see cref="IsStructInitAhead"/> decides at
    /// the primary, before the postfix loop runs, and it takes everything shaped like
    /// <c>Name { }</c> or <c>Name { field = … }</c>. What arrives here is what it left.</para>
    ///
    /// <para>The cost is one error message: a call statement whose ';' is missing, followed by a
    /// block, used to be "expected ';'" and now reads as a trailing lambda. Kotlin and Swift pay
    /// the same, and they have no ';' to miss.</para></summary>
    private bool IsTrailingLambdaAhead(Expr operand) =>
        operand switch
        {
            // At the START OF A STATEMENT an initializer is what §6.8 keeps out: 'Point { x = 1 };'
            // must stay the error it is rather than turning into a call with a trailing lambda.
            // What the braces hold tells the two apart there as everywhere: a block of
            // statements after a bare name is the call it looks like, 'run { total = 5; }'.
            // After a member or a call the brace is the lambda anywhere.
            IdentifierExpr => _allowStructInit || !InitializerBodyAhead(0),
            MemberExpr or CallExpr => true,
            _ => false,
        };

    /// <summary>A macro's expansion site: the name, its '!', then '(args)', a block, or
    /// both. The arguments are expressions as written; the block is a value block, so its last
    /// expression may stand without ';' ('retry!(3) { try fetch(url) }').</summary>
    private MacroCallExpr ParseMacroCall()
    {
        var nameTok = _buffer.Advance();
        var bang = _buffer.Advance();
        var arguments = new List<Expr>();
        var end = bang.Span;
        if (_buffer.Match(TokenKind.LParen))
        {
            if (!_buffer.Check(TokenKind.RParen))
            {
                do arguments.Add(ParseSubExpr());
                while (_buffer.Match(TokenKind.Comma) && !_buffer.Check(TokenKind.RParen));
            }
            end = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after the macro's arguments").Span;
        }
        Block? trailing = null;
        if (_buffer.Check(TokenKind.LBrace))
        {
            trailing = ParseBlock(valueBlock: true);
            end = trailing.Span;
        }
        return new MacroCallExpr(_sm.Slice(nameTok.Span).ToString(), arguments.ToArray(), trailing, Span.Union(nameTok.Span, end))
            { NameSpan = nameTok.Span, BangSpan = bang.Span };
    }

    private int _quoteDepth;
    private List<Expr>? _splices;

    /// <summary><c>quote { ... }</c>: declarations when the block opens with
    /// one, statements otherwise - a value block, so a last expression without ';' is the tail,
    /// and the quote an expression. Inside, '#{' is a splice.</summary>
    private Expr ParseQuote()
    {
        var kw = _buffer.Advance(); // 'quote'
        if (!_buffer.Check(TokenKind.LBrace))
        {
            _de.Report("LYR-PAR0063", Severity.Error, _buffer.Current.Span, "'quote' takes a block: 'quote { ... }'");
            return new ErrorExpr(kw.Span);
        }
        var savedSplices = _splices;
        _splices = [];
        _quoteDepth++;
        try
        {
            Node[] content;
            Span end;
            var declarations = AtQuotedDeclaration();
            if (declarations)
            {
                _buffer.Advance(); // '{'
                var decls = new List<Decl>();
                while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
                {
                    var before = _buffer.Position;
                    decls.Add(ParseTopLevelDecl([]));
                    TakeBlockMembers(decls);
                    if (_buffer.Position == before && !_buffer.AtEnd) _buffer.Advance();
                }
                end = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close 'quote'").Span;
                content = [.. decls];
            }
            else
            {
                var block = ParseBlock(valueBlock: true);
                content = [.. block.Statements];
                end = block.Span;
            }
            return new QuoteExpr(content, _splices.ToArray(), declarations, Span.Union(kw.Span, end));
        }
        finally
        {
            _quoteDepth--;
            _splices = savedSplices;
        }
    }

    private bool AtQuotedDeclaration()
    {
        var next = _buffer.Peek(1).TokenKind;
        return next is TokenKind.Fn or TokenKind.Macro or TokenKind.Struct or TokenKind.Class or TokenKind.Enum
            or TokenKind.Interface or TokenKind.Extend or TokenKind.Pub or TokenKind.Internal or TokenKind.Private
            or TokenKind.Inline or TokenKind.AtIdentifier
            || PeekContextual(1, "type") || PeekContextual(1, "extern");
    }

    /// <summary><c>#{e}</c>: the expression is the function's code, kept in the
    /// quote's list; the content holds the splice by its index.</summary>
    private SpliceExpr ParseSplice()
    {
        var hash = _buffer.Advance(); // '#'
        _buffer.Advance(); // '{'
        var inner = ParseSubExpr();
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close the splice");
        var index = _splices!.Count;
        _splices.Add(inner);
        return new SpliceExpr(index, inner, Span.Union(hash.Span, close.Span));
    }

    /// <summary>
    /// <c>{ it * 2 }</c> or <c>{ println(it); }</c>: a trailing lambda's body. Without a ';' at
    /// the block's own level the braces hold ONE expression and the lambda yields it; with one
    /// they hold statements, exactly as '=> { … }' does — a value block, whose tail is the
    /// lambda's result: <c>{ let d = it * 2; d + 1 }</c>.
    /// </summary>
    private LambdaExpr ParseTrailingLambda()
    {
        var open = _buffer.Current; // '{'

        // '{ acc, x => … }', '{ (k, v) => … }': a parameter list before '=>' names
        // the parameters instead of the implicit 'it'; the body is the rest of the block, a
        // value block whose tail is the result.
        if (TrailingParametersAhead())
        {
            _buffer.Advance(); // '{'
            var parameters = new List<LambdaParam>();
            while (true)
            {
                var isKept = LambdaKeepMark();
                var mark = LambdaPlaceMark();
                if (_buffer.Check(TokenKind.LParen))
                {
                    var patternStart = new Span(_buffer.Current.Span.File, _buffer.Current.Span.Start, _buffer.Current.Span.Start);
                    var pattern = ParseTuplePattern();
                    parameters.Add(new LambdaParam("_", null, pattern.Span) { NameSpan = patternStart, Pattern = pattern });
                }
                else
                {
                    var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0013",
                        $"expected lambda parameter name, got {Shown(_buffer.Current)}");
                    parameters.Add(new LambdaParam(_sm.Slice(nameTok.Span).ToString(), null,
                        mark is { } from ? Span.Union(from, nameTok.Span) : nameTok.Span)
                        { NameSpan = nameTok.Span, IsPlace = mark is not null, IsKept = isKept });
                }
                if (!_buffer.Match(TokenKind.Comma)) break;
            }
            _buffer.Expect(TokenKind.FatArrow, "LYR-PAR0012", $"expected '=>' after the parameters, got {Shown(_buffer.Current)}");
            var rest = OutsideLoops(() => ParseBlockRest(open, valueBlock: true));
            return new LambdaExpr(parameters.ToArray(), null, rest, Span.Union(open.Span, rest.Span)) { Form = LambdaForm.Trailing };
        }
        // 'it' is implicit: the source does not write it, so its name span is empty.
        var it = new LambdaParam("it", null, open.Span)
            { NameSpan = new Span(open.Span.File, open.Span.Start, open.Span.Start), Implicit = true };

        Node body;
        if (HoldsStatements())
        {
            body = OutsideLoops(() => ParseBlock(valueBlock: true));
        }
        else
        {
            _buffer.Advance(); // '{'
            var expr = OutsideLoops(() => ParseSubExpr());
            var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close the lambda body");
            body = expr;
            return new LambdaExpr([it], null, body, Span.Union(open.Span, close.Span)) { Form = LambdaForm.Trailing };
        }
        return new LambdaExpr([it], null, body, Span.Union(open.Span, body.Span)) { Form = LambdaForm.Trailing };
    }

    /// <summary>The <c>&amp;</c> before a lambda parameter, where one stands: the parameter takes a
    /// place. Before a pattern it is refused — a pattern binds the values it takes apart, and a
    /// place is one name for the caller's.</summary>
    private Span? LambdaPlaceMark()
    {
        if (!_buffer.Check(TokenKind.Amp)) return null;
        var mark = _buffer.Advance().Span;
        if (_buffer.Check(TokenKind.LParen))
            _de.Report("LYR-PAR0058", Severity.Error, mark,
                "'&' marks a parameter that takes a place, and a place has a name — a pattern binds the values it takes apart");
        return mark;
    }

    /// <summary>Is there a parameter list before a <c>=&gt;</c> right after the <c>{</c> at the
    /// cursor? Names or parenthesized patterns, each with the '&amp;' of a place before it or
    /// without, comma-separated, then the arrow.</summary>
    /// <summary><c>(keep r) =&gt; …</c>: the word before a parameter's name; alone it is a name.</summary>
    private bool LambdaKeepMark()
    {
        if (!AtContextual("keep") || _buffer.Peek(1).TokenKind
            is not (TokenKind.Identifier or TokenKind.Amp or TokenKind.LParen)) return false;
        _buffer.Advance();
        return true;
    }

    private bool TrailingParametersAhead()
    {
        var i = 1;
        while (true)
        {
            if (AtContextualAt(i, "keep") && _buffer.Peek(i + 1).TokenKind
                is TokenKind.Identifier or TokenKind.Amp or TokenKind.LParen) i++;
            if (_buffer.Peek(i).TokenKind == TokenKind.Amp) i++; // '&n': a place parameter's mark
            if (_buffer.Peek(i).TokenKind == TokenKind.Identifier) i++;
            else if (_buffer.Peek(i).TokenKind == TokenKind.LParen)
            {
                var depth = 0;
                while (true)
                {
                    var kind = _buffer.Peek(i).TokenKind;
                    if (kind == TokenKind.Eof) return false;
                    if (kind == TokenKind.LParen) depth++;
                    if (kind == TokenKind.RParen && --depth == 0) { i++; break; }
                    i++;
                }
            }
            else return false;
            if (_buffer.Peek(i).TokenKind == TokenKind.FatArrow) return true;
            if (_buffer.Peek(i).TokenKind != TokenKind.Comma) return false;
            i++;
        }
    }

    // Does the block at the cursor contain a ';' at its own level, or begin with a statement
    // keyword? Then it is a statement block rather than a single expression. An empty one is
    // a block of no statements — 'subtest("row") { }' a lambda that does nothing, as '() => { }'
    // is — not an expression missing.
    private bool HoldsStatements()
    {
        if (_buffer.Peek(1).TokenKind == TokenKind.RBrace) return true;
        // An 'if' that is a statement — no final 'else', more behind it —
        // makes the braces a block; one that is an expression is the ONE expression they hold.
        if (_buffer.Peek(1).TokenKind == TokenKind.If && !IfIsExpression(1)) return true;
        if (_buffer.Peek(1).TokenKind is TokenKind.Let or TokenKind.Var or TokenKind.Return
            or TokenKind.Throw or TokenKind.Defer or TokenKind.Try or TokenKind.While or TokenKind.For
            or TokenKind.Do or TokenKind.Break or TokenKind.Continue or TokenKind.Yield or TokenKind.LBrace)
            return true;
        var depth = 0;
        for (var i = 0; ; i++)
        {
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace: depth++; break;
                case TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace:
                    depth--;
                    if (depth == 0) return false;
                    break;
                case TokenKind.Semicolon when depth == 1: return true;
                case TokenKind.Eof: return true;
            }
        }
    }

    /// <summary>
    /// Lookahead from '(': balances parentheses up to the matching ')' and checks whether a
    /// '=&gt;' follows directly. Only then is it a lambda. Resolves lambda vs tuple vs grouping
    /// without backtracking.
    /// </summary>
    private bool IsLambdaAhead()
    {
        var depth = 0;
        for (var i = 0; ; i++)
        {
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.LParen:
                case TokenKind.LBracket:
                case TokenKind.LBrace:
                    depth++;
                    break;
                case TokenKind.RParen:
                case TokenKind.RBracket:
                case TokenKind.RBrace:
                    depth--;
                    if (depth == 0) return LambdaTailAhead(i + 1);
                    break;
                case TokenKind.Eof:
                    return false;
            }
        }
    }

    // After the closing ')': either '=>' directly OR ': TypeExpr =>' with a return annotation.
    // The type is skipped by token classification only, as in SkipTypeArgs.
    private bool LambdaTailAhead(int i)
    {
        if (_buffer.Peek(i).TokenKind == TokenKind.FatArrow) return true;
        if (_buffer.Peek(i).TokenKind != TokenKind.Colon) return false;
        var depth = 0;
        for (var j = i + 1; ; j++)
        {
            switch (_buffer.Peek(j).TokenKind)
            {
                case TokenKind.FatArrow when depth == 0: return true;
                case TokenKind.LParen or TokenKind.LBracket: depth++; break;
                case TokenKind.RParen or TokenKind.RBracket: depth--; if (depth < 0) return false; break;
                case TokenKind.Identifier or TokenKind.Dot or TokenKind.Comma or TokenKind.Question
                    or TokenKind.Fn or TokenKind.Arrow or TokenKind.Less or TokenKind.Greater
                    or TokenKind.Shr or TokenKind.IntLiteral:
                    break; // type-like
                case TokenKind.Star or TokenKind.Mut or TokenKind.QuestionQuestion when IsTypeMarkAt(j):
                    break;
                default: return false; // ';', a literal or an operator is no lambda tail
            }
        }
    }

    // ---------------------------------------------------------------------
    // Type expressions.
    // ---------------------------------------------------------------------

    /// <param name="allowThrows">Whether a trailing <c>throws</c> belongs to the TYPE. False in a
    /// function's return position, where the clause is the FUNCTION's and has been since 1.0:
    /// reading 'fn f(): MyType throws E' as a throwing type would silently retype every existing
    /// signature. A coroutine function needs nothing there — the checker moves its clause into the
    /// coroutine type, which is what that clause has always meant.</param>
    private TypeNode ParseType(bool allowThrows = true)
    {
        if (++_depth > MaxNesting || !StackGuard.HasRoom()) { _depth--; throw new NestingTooDeep(_buffer.Current.Span); }
        try { return ParseTypeInner(allowThrows); }
        finally { _depth--; }
    }

    private TypeNode ParseTypeInner(bool allowThrows)
    {
        // '?T', and since Lyric 5 '??T': an optional of an optional is
        // a type. The lexer hands '??' over as one token, the coalesce operator; in type
        // position it is two levels.
        // '*T' and '*mut T' are prefixes beside '?', applied from the inside out as written.
        List<(Token At, bool? Pointer)>? prefixes = null;
        while (true)
        {
            var at = _buffer.Current;
            if (_buffer.Match(TokenKind.Question)) (prefixes ??= []).Add((at, null));
            else if (_buffer.Match(TokenKind.QuestionQuestion)) { (prefixes ??= []).Add((at, null)); prefixes.Add((at, null)); }
            else if (_buffer.Match(TokenKind.Star))
            {
                (prefixes ??= []).Add((at, _buffer.Match(TokenKind.Mut)));
                _namesPointers = true;
            }
            else break;
        }

        var type = ParseTypeAtom(returned: !allowThrows);

        // 'Self.[f]' (Lyric 5): the type of the field a round's variable names
        if (type is NamedType && _buffer.Check(TokenKind.Dot) && _buffer.Peek(1).TokenKind == TokenKind.LBracket)
        {
            _buffer.Advance();
            _buffer.Advance();
            var info = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0026", "expected the name of a round's variable in 'T.[f]'");
            var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close 'T.[f]'");
            type = new FieldTypeByInfo(type, _sm.Slice(info.Span).ToString(), info.Span, Span.Union(type.Span, close.Span));
        }

        while (_buffer.Check(TokenKind.LBracket)) // T[]
        {
            _buffer.Advance();

            // 'T[3]' is the inline array: a value of that many
            // elements. The length is a number or the name of a constant.
            int? length = null;
            NamedLength? named = null;
            if (LengthNameAhead() is var parts and > 0)
            {
                var first = _buffer.Current.Span;
                var last = first;
                var path = new List<string>();
                var spans = new List<Span>();
                for (var i = 0; i < parts; i++)
                {
                    var token = _buffer.Advance();
                    last = token.Span;
                    if (token.TokenKind != TokenKind.Identifier) continue;
                    path.Add(_sm.Slice(token.Span).ToString());
                    spans.Add(token.Span);
                }
                named = new NamedLength([.. path], Span.Union(first, last), [.. spans]);
            }
            else if (_buffer.Check(TokenKind.IntLiteral))
            {
                var sizeTok = _buffer.Advance();
                var text = _sm.Slice(sizeTok.Span).ToString().Replace("_", "");
                if (!int.TryParse(text, out var n) || n <= 0)
                    _de.Report("LYR-PAR0043", Severity.Error, sizeTok.Span,
                        "the length of an inline array is a positive decimal literal",
                        ReadAsTypeArguments());
                else length = n;
            }
            else if (!_buffer.Check(TokenKind.RBracket) && LengthAhead() is var taken and > 0)
            {
                // 'int[2 * N]': one message, and the brackets are read to their end
                var from = _buffer.Current.Span;
                var to = from;
                for (var i = 0; i < taken; i++) to = _buffer.Advance().Span;
                _de.Report("LYR-PAR0043", Severity.Error, Span.Union(from, to),
                    "the length of an inline array is a positive decimal literal or the name of a 'const' — a computation is none",
                    DiagnosticNote.Help($"write the number, or '{_sm.Slice(type.Span)}[]' for an array whose length the program decides"));
            }
            var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close array type");
            _readNamedLength |= named is not null;
            type = new ArrayType(type, Span.Union(type.Span, close.Span)) { Length = length, LengthName = named };
        }

        // 'Coroutine<int> throws Exception'. Binds tighter than '?', so '?Coroutine<int> throws E'
        // is an optional of the throwing coroutine rather than the other way round — the throwing
        // is a property of the coroutine, and an optional of it is still one value or none.
        if (allowThrows && AtContextual("throws"))
        {
            // One type, several in brackets as a function's clause writes them, or none for the root.
            var tk = _buffer.Advance();
            var thrown = _buffer.Check(TokenKind.LBracket) ? ParseThrownList(tk.Span) : StartsType() ? new ThrowsClause([ParseType()], tk.Span) : new ThrowsClause([], tk.Span);
            type = new ThrowingType(type, thrown.Types, Span.Union(type.Span, thrown.Types is [.., var last] ? last.Span : thrown.Span));
        }

        for (var i = (prefixes?.Count ?? 0) - 1; i >= 0; i--)
        {
            var (at, pointer) = prefixes![i];
            var span = Span.Union(at.Span, type.Span);
            type = pointer is { } mutable ? new PointerType(type, mutable, span) : new NullableType(type, span);
        }
        return type;
    }

    /// <summary>The tokens of a name, <c>size</c> or <c>Limits.size</c>, that the brackets hold and
    /// nothing else; 0 where they hold something else.</summary>
    private int LengthNameAhead()
    {
        for (var i = 0; ; i += 2)
        {
            if (_buffer.Peek(i).TokenKind != TokenKind.Identifier) return 0;
            if (_buffer.Peek(i + 1).TokenKind == TokenKind.RBracket) return i + 1;
            if (_buffer.Peek(i + 1).TokenKind != TokenKind.Dot) return 0;
        }
    }

    /// <summary>How many tokens stand before the ']' that closes the brackets the cursor is in,
    /// where one does before the statement or the declaration goes on; else 0.</summary>
    private int LengthAhead()
    {
        var depth = 0;
        for (var i = 0; ; i++)
        {
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.LParen or TokenKind.LBracket:
                    depth++;
                    break;
                case TokenKind.RBracket when depth == 0:
                    return i;
                case TokenKind.RParen when depth == 0:
                    return 0;
                case TokenKind.RParen or TokenKind.RBracket:
                    depth--;
                    break;
                case TokenKind.LBrace or TokenKind.RBrace or TokenKind.Semicolon or TokenKind.Equal or TokenKind.Eof:
                    return 0;
            }
        }
    }

    /// <summary>
    /// <c>[T; n]</c>, another language's array of <c>n</c> elements: read as the <c>T[n]</c> it
    /// is here, with one message. <c>null</c> where the brackets are not of that shape.
    /// </summary>
    private TypeNode? ParseForeignArrayType()
    {
        var depth = 0;
        var semicolon = -1;
        for (var i = 1; ; i++)
        {
            var kind = _buffer.Peek(i).TokenKind;
            if (kind is TokenKind.LParen or TokenKind.LBracket) depth++;
            else if (kind is TokenKind.RParen or TokenKind.RBracket && depth > 0) depth--;
            else if (kind == TokenKind.Semicolon && depth == 0 && semicolon < 0) semicolon = i;
            else if (kind == TokenKind.RBracket) break;
            else if (kind is TokenKind.RParen or TokenKind.LBrace or TokenKind.RBrace or TokenKind.Equal or TokenKind.Eof
                     || kind == TokenKind.Semicolon && depth == 0)
                return null;
        }
        if (semicolon < 0 || _buffer.Peek(semicolon + 1).TokenKind is not (TokenKind.IntLiteral or TokenKind.Identifier)
            || _buffer.Peek(semicolon + 2).TokenKind != TokenKind.RBracket)
            return null;

        var open = _buffer.Advance().Span;
        var element = ParseType();
        _buffer.Advance(); // ';'
        var size = _buffer.Advance();
        var close = _buffer.Advance().Span;
        var whole = Span.Union(open, close);
        var elementText = _sm.Slice(element.Span).ToString();
        if (element is not (NamedType or ArrayType)) elementText = $"({elementText})";
        var sizeText = _sm.Slice(size.Span).ToString();
        var written = $"{elementText}[{sizeText}]";
        int? length = size.TokenKind == TokenKind.IntLiteral && int.TryParse(sizeText.Replace("_", ""), out var n) && n > 0
            ? n : null;
        DiagnosticNote[] notes = length is null
            ? [DiagnosticNote.Help("the length of an inline array is a positive decimal literal")]
            : [DiagnosticNote.Suggest("write the type", new Replacement(whole, written, Applicability.Safe))];
        _de.Report(new Diagnostic("LYR-PAR0011", Severity.Error, whole, $"an array of a fixed length is written '{written}'", notes));
        return new ArrayType(element, whole) { Length = length };
    }

    /// <summary>Does a type start here? Asked after a type-level <c>throws</c>, which may stand
    /// alone: <c>Coroutine&lt;int&gt; throws</c> before a ',', a ')' or an '=' throws anything.</summary>
    private bool StartsType() => _buffer.Current.TokenKind
        is TokenKind.Identifier or TokenKind.Fn or TokenKind.LParen or TokenKind.Question
            or TokenKind.QuestionQuestion or TokenKind.Star;

    /// <summary>Whether a '*', the 'mut' behind one or a '??' at <paramref name="i"/> stands where a
    /// type begins, so that a lookahead over a type may pass it. After a name or a number a '*' is
    /// a multiplication and a '??' is the operator.</summary>
    private bool IsTypeMarkAt(int i)
    {
        var before = _buffer.Peek(i - 1).TokenKind;
        return _buffer.Peek(i).TokenKind == TokenKind.Mut
            ? before == TokenKind.Star
            : before is TokenKind.Less or TokenKind.Comma or TokenKind.LParen or TokenKind.Star
                or TokenKind.Question or TokenKind.QuestionQuestion or TokenKind.Mut or TokenKind.Arrow
                or TokenKind.Colon;
    }

    /// <param name="returned">Whether the type stands, without parentheses, where a 'throws'
    /// behind it is somebody else's: as the return type of a declaration, of a lambda or of a
    /// function type.</param>
    private TypeNode ParseTypeAtom(bool returned = false)
    {
        var cur = _buffer.Current;
        switch (cur.TokenKind)
        {
            // 'v: #{t}' inside a quote: a Type spliced in, "#i" in the content
            case TokenKind.Hash when _quoteDepth > 0 && _buffer.Peek(1).TokenKind == TokenKind.LBrace:
            {
                var splice = ParseSplice();
                return new NamedType(["#" + splice.Index], [], splice.Span) { NameSpan = splice.Span };
            }
            case TokenKind.Fn:
                return ParseFunctionType(returned);
            // 'extern "C" fn(int) -> int': a pointer to a C function; the ABI is the checker's to know
            case TokenKind.Identifier when AtContextual("extern") && _buffer.Peek(1).TokenKind == TokenKind.StringLiteral
                                           && _buffer.Peek(2).TokenKind == TokenKind.Fn:
            {
                var word = _buffer.Advance().Span;
                var abiTok = _buffer.Advance();
                var abi = LiteralDecoder.DecodeString(_sm.Slice(abiTok.Span), abiTok.Span, _de, _sm);
                var fn = ParseFunctionType(returned);
                return fn with { Abi = abi, AbiSpan = abiTok.Span, Span = Span.Union(word, fn.Span) };
            }
            case TokenKind.LParen when ArrowBehindParentheses():
                return ParseFunctionTypeWithoutWord();
            case TokenKind.LParen:
                return ParseParenthesizedType();
            case TokenKind.LBracket when ParseForeignArrayType() is { } written:
                return written;
            case TokenKind.Identifier:
            {
                _buffer.Advance();
                var path = new List<string> { _sm.Slice(cur.Span).ToString() };
                var end = cur.Span;
                var nameSpan = cur.Span;
                // a '.[' ends the path: 'Self.[f]' is the type of a round's field
                while (!(_buffer.Check(TokenKind.Dot) && _buffer.Peek(1).TokenKind == TokenKind.LBracket)
                       && _buffer.Match(TokenKind.Dot))
                {
                    var seg = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0011",
                        $"expected identifier in type path, got {Shown(_buffer.Current)}");
                    path.Add(_sm.Slice(seg.Span).ToString());
                    end = seg.Span;
                    nameSpan = seg.Span;
                }
                TypeNode[] args = [];
                string?[]? names = null;
                var writable = false;
                if (_buffer.Check(TokenKind.Less))
                {
                    writable = _buffer.Peek(1).TokenKind == TokenKind.Mut;
                    args = ParseTypeArguments(out var closeSpan, out names, allowMut: true);
                    end = closeSpan;
                }
                return new NamedType(path.ToArray(), args, Span.Union(cur.Span, end))
                    { NameSpan = nameSpan, ArgumentNames = names, WritableView = writable };
            }
            default:
                _de.Report("LYR-PAR0011", Severity.Error, cur.Span, $"expected a type, got {Shown(cur)}");
                return new ErrorType(cur.Span);
        }
    }

    private FunctionType ParseFunctionType(bool returned = false, bool wordless = false)
    {
        var start = wordless ? _buffer.Current : _buffer.Advance(); // 'fn', or the '(' where it was left out
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0008", "expected '(' after 'fn' in function type");
        var parameters = new List<TypeNode>();
        // 'fn(&int) -> void': the mark at the parameter's start, the type unmarked.
        var places = new List<bool>();
        // 'fn(keep Slice<int>) -> void': the word before the type; 'keep' alone is a type's name.
        var kept = new List<bool>();
        if (!_buffer.Check(TokenKind.RParen))
            do
            {
                var keeps = AtContextual("keep") && _buffer.Peek(1).TokenKind
                    is TokenKind.Identifier or TokenKind.Amp or TokenKind.Question or TokenKind.Fn or TokenKind.Star or TokenKind.LParen;
                if (keeps) _buffer.Advance();
                kept.Add(keeps);
                places.Add(_buffer.Match(TokenKind.Amp));
                parameters.Add(ParseType());
            } while (_buffer.Match(TokenKind.Comma) && !_buffer.Check(TokenKind.RParen));
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' in function type");
        _buffer.Expect(TokenKind.Arrow, "LYR-PAR0015",
            $"expected '->' in function type, got {Shown(_buffer.Current)}");
        // A 'throws' after the return type is the function TYPE's set: the return type is
        // read without the coroutine suffix.
        _groupedType = null;
        var returnType = ParseType(allowThrows: false);
        var grouped = ReferenceEquals(_groupedType, returnType);
        ThrowsClause? throws = null;
        if (AtContextual("throws"))
        {
            // … unless this function type is itself a return type: 'fn make(): fn() -> int throws E'
            // — the returned function's set, or make's? The nearest took it, and a reader could
            // not know. Parentheses say whose it is; it is still read as the
            // nearest's, so that one mistake gives one message.
            if (returned)
            {
                var written = _sm.Slice(Span.Union(start.Span, returnType.Span)).ToString();
                _de.Report("LYR-PAR0056", Severity.Error, _buffer.Current.Span,
                    $"this 'throws' stands behind '{written}', a function type that is itself a return type — it could be "
                    + "the set of the function returned or of the one that returns it",
                    DiagnosticNote.Help($"'({written} throws …)' is a function that throws; '({written}) throws …' gives the set to the one that returns it"));
            }
            throws = ParseTypeThrows(_buffer.Advance().Span);
        }
        return new FunctionType(parameters.ToArray(), returnType,
            Span.Union(start.Span, throws?.Span ?? returnType.Span))
            { Throws = throws, Places = places.Contains(true) ? places.ToArray() : [], Kept = kept.Contains(true) ? kept.ToArray() : [], ReturnGrouped = grouped };
    }

    /// <summary>
    /// What follows a function type's <c>throws</c>: a bracketed list,
    /// one type, or nothing — the bare form, <c>Error</c> — where no type starts. Unlike a
    /// declaration's clause, a comma ends the type: in <c>fn(f: fn() -&gt; void throws A, b: B)</c> it
    /// separates two parameters, so several types without the brackets are no list here.
    /// </summary>
    private ThrowsClause ParseTypeThrows(Span keyword)
    {
        if (_buffer.Check(TokenKind.LBracket)) return ParseThrownList(keyword);
        if (!StartsType()) return new ThrowsClause([], keyword);
        var one = ParseType(allowThrows: false);
        return new ThrowsClause([one], Span.Union(keyword, one.Span));
    }

    /// <summary>
    /// <c>(</c> in type position: either a TUPLE, from two elements on, or a plain GROUPING.
    ///
    /// <para>No conflict between the two, because Lyric has no 1-tuple: <c>TupleType</c> requires
    /// arity 2. Rust needs <c>(T,)</c> for this; here the spot is free.</para>
    ///
    /// <para>What the grouping is for: <c>fn(A) -&gt; R</c> is the only type in the language open
    /// to the right — <c>fn(int) -&gt; void[]</c> reads as a function returning <c>void[]</c>, and
    /// an array of function values could not be written at all. The precedence stays as it is.</para>
    /// </summary>
    private TypeNode ParseParenthesizedType()
    {
        var open = _buffer.Advance(); // '('

        var elems = new List<TypeNode>();
        var labels = new List<string?>();
        var labelSpans = new List<Span>();
        var sawComma = false;
        do
        {
            // '(x: int, y: int)': a label before an element, 'name' then ':'.
            if (_buffer.Check(TokenKind.Identifier) && _buffer.Peek(1).TokenKind == TokenKind.Colon)
            {
                var labelTok = _buffer.Advance();
                labels.Add(_sm.Slice(labelTok.Span).ToString());
                labelSpans.Add(labelTok.Span);
                _buffer.Advance(); // ':'
            }
            else
            {
                labels.Add(null);
                labelSpans.Add(default);
            }
            elems.Add(ParseType());
            if (!_buffer.Match(TokenKind.Comma)) break;
            sawComma = true;
        } while (!_buffer.Check(TokenKind.RParen));

        var close = _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' to close type");
        var span = Span.Union(open.Span, close.Span);

        // One element WITHOUT a comma is a grouping: the inner type moves up unchanged. With a
        // comma ('(T,)') a tuple was meant, and its second element is missing.
        if (elems.Count == 1 && !sawComma && labels[0] is null) return _groupedType = elems[0];

        if (elems.Count < 2) // no upper bound
            _de.Report("LYR-PAR0010", Severity.Error, span, "tuple types need at least 2 elements");
        for (var i = 0; i < labels.Count; i++)
            if (labels[i] is { } l && labels.IndexOf(l) is var first && first != i)
                _de.Report(new Diagnostic("LYR-PAR0010", Severity.Error, labelSpans[i],
                    $"tuple label '{l}' is given twice")
                {
                    PrimaryLabel = "duplicate label",
                    Labels = labelSpans[first].File.IsValid
                        ? [new LabeledSpan(labelSpans[first], "first used here")]
                        : null,
                });

        return new TupleType(elems.ToArray(), span) { Labels = labels.Any(l => l is not null) ? labels.ToArray() : null };
    }

    /// <summary>The type the last grouping held, '(T)': a grouping leaves no node, and behind a
    /// return type its parentheses say whose a 'throws' is. A return type that IS
    /// this node was written in parentheses — one with something around them, '(T)[]' or '?(T)',
    /// is another node.</summary>
    private TypeNode? _groupedType;

    private TypeNode[] ParseTypeArguments(out Span closeSpan) => ParseTypeArguments(out closeSpan, out _);

    /// <param name="names">'Item = int': the associated type an argument fixes, by
    /// index, <c>null</c> for a positional one; <c>null</c> as a whole when none is named.</param>
    private TypeNode[] ParseTypeArguments(out Span closeSpan, out string?[]? names, bool allowMut = false)
    {
        _buffer.Expect(TokenKind.Less, "LYR-PAR0009", "expected '<' to open type arguments");
        var args = new List<TypeNode>();
        List<string?>? written = null;
        if (allowMut) _buffer.Match(TokenKind.Mut); // 'Slice<mut T>', which the caller saw
        do
        {
            string? name = null;
            if (_buffer.Check(TokenKind.Identifier) && _buffer.Peek(1).TokenKind == TokenKind.Equal)
            {
                name = _sm.Slice(_buffer.Advance().Span).ToString();
                _buffer.Advance();
            }
            args.Add(ParseTypeArgument());
            if (name is not null) written ??= new List<string?>(Enumerable.Repeat<string?>(null, args.Count - 1));
            written?.Add(name);
        } while (_buffer.Match(TokenKind.Comma)
                 && _buffer.Current.TokenKind is not (TokenKind.Greater or TokenKind.Shr or TokenKind.GreaterEqual or TokenKind.ShrEqual));
        names = written?.ToArray();

        // Nested generics: split '>>', '>=' and '>>=' into single '>' tokens.
        if (_buffer.Current.TokenKind is TokenKind.Shr or TokenKind.ShrEqual or TokenKind.GreaterEqual)
            _buffer.SplitCurrentGreater();

        closeSpan = _buffer.Expect(TokenKind.Greater, "LYR-PAR0009",
            $"expected '>' to close type arguments, got {Shown(_buffer.Current)}").Span;
        return args.ToArray();
    }

    /// <summary>A type, or the value of a value parameter.</summary>
    private TypeNode ParseTypeArgument()
    {
        var current = _buffer.Current;
        if (current.TokenKind == TokenKind.IntLiteral)
        {
            var (value, suffix) = LiteralDecoder.DecodeInt(_sm.Slice(current.Span), current.Span, _de);
            _buffer.Advance();
            return new ValueTypeNode(new IntLiteralExpr(value, suffix, current.Span), current.Span);
        }

        var type = ParseType();
        return type is NamedType named ? named with { IsArgument = true } : type;
    }

    private (string Text, Span Span) ExpectMemberName(string after)
    {
        var current = _buffer.Current;
        if (current.TokenKind is TokenKind.Return or TokenKind.Let or TokenKind.Var or TokenKind.If
            or TokenKind.Else or TokenKind.While or TokenKind.For or TokenKind.Match or TokenKind.Break
            or TokenKind.Continue or TokenKind.Throw or TokenKind.Try or TokenKind.Catch or TokenKind.Fn
            or TokenKind.Struct or TokenKind.Class or TokenKind.Enum or TokenKind.Interface
            or TokenKind.Extend or TokenKind.Import or TokenKind.Pub
            or TokenKind.RBrace or TokenKind.Semicolon or TokenKind.Eof)
        {
            var anchor = new Span(current.Span.File, current.Span.Start, current.Span.Start);
            _de.Report("LYR-PAR0003", Severity.Error, anchor,
                $"expected member name after {after}, got {Shown(current)}");
            return ("", anchor);
        }

        var token = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0003",
            $"expected member name after {after}, got {Shown(current)}");
        return (_sm.Slice(token.Span).ToString(), token.Span);
    }
}
