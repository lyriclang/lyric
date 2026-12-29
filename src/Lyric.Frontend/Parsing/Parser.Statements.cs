using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;

namespace Lyric.Parsing;

/// <summary>
/// The statement parser, recursive descent. Dispatch is on the first token; anything without a
/// statement keyword is an <c>ExprStmt</c>. Control statements hold their body as a <c>Block</c>.
/// Like the rest of the parser: never throw,
/// reporting errors as LYR-PAR#### plus an ErrorStmt or ErrorExpr, then carrying on as best it can.
/// </summary>
public sealed partial class Parser
{
    /// <summary>Every statement of the text, to its end, as a block body would hold them — what
    /// <c>std.syntax</c>'s <c>parseStmts</c> reads. A last expression without its <c>;</c>
    /// is the tail, as in a value block.</summary>
    public Stmt[] ParseStatements()
    {
        var stmts = new List<Stmt>();
        var savedTail = _allowTail;
        var savedStructInit = _allowStructInit;
        _allowTail = true;
        _allowStructInit = true;
        _tailAtEnd = true;
        while (!_buffer.AtEnd)
        {
            if (_buffer.Match(TokenKind.Semicolon)) continue; // an empty statement says nothing
            var before = _buffer.Position;
            stmts.Add(ParseStmt());
            if (_buffer.Position == before && !_buffer.AtEnd) _buffer.Advance();
        }
        _allowTail = savedTail;
        _allowStructInit = savedStructInit;
        _tailAtEnd = false;
        return stmts.ToArray();
    }

    /// <summary>Entry point for exactly ONE statement; a block covers sequences.</summary>
    public Stmt ParseStatement()
    {
        var stmt = ParseStmt();
        if (!_buffer.AtEnd)
            _de.Report("LYR-PAR0001", Severity.Error, _buffer.Current.Span,
                $"unexpected token after statement: {Shown(_buffer.Current)}");
        return stmt;
    }

    private Stmt ParseStmt()
    {
        NeedStack();
        return ParseStmtInner();
    }

    private Stmt ParseStmtInner() => _buffer.Current.TokenKind switch
    {
        // 'name:' at the start of a statement is a loop label — nothing else begins that way
        // (§6.8: an expression statement is a call, an assignment or 'resume').
        TokenKind.Identifier when _buffer.Peek(1).TokenKind == TokenKind.Colon => ParseLabeled(),
        // 'using let f = …;': contextual, as nothing else starts with a name and 'let'.
        TokenKind.Identifier when AtContextual("using") && _buffer.Peek(1).TokenKind is TokenKind.Let or TokenKind.Var
            => ParseUsing(),
        // 'loop { … }': contextual, as 'loop' before a brace starts nothing else. A
        // statement here — no ';' after its block — and an expression anywhere else.
        TokenKind.Identifier when IsLoopAhead(0) => LoopStatement(ParseLoop(null, default)),
        // 'unsafe { … }': contextual as 'loop' is; a statement, and the block it stands before
        TokenKind.Identifier when AtContextual("unsafe") && _buffer.Peek(1).TokenKind == TokenKind.LBrace => ParseUnsafe(),
        TokenKind.LBrace => ParseBlock(),
        TokenKind.Import => ParseLocalImport(VisibilityWord.None, _buffer.Current.Span),
        TokenKind.Pub or TokenKind.Internal or TokenKind.Private when _buffer.Peek(1).TokenKind == TokenKind.Import
            => ParseLocalVisibilityImport(),
        TokenKind.Let or TokenKind.Var => ParseBinding(),
        // 'const x = …;': contextual, as a name followed by a name starts no expression
        TokenKind.Identifier when AtConstDeclaration() => ParseBinding(),
        // a local 'fn'
        TokenKind.Fn when _buffer.Peek(1).TokenKind == TokenKind.Identifier => ParseLocalFunction(),
        TokenKind.Comptime when AtComptimeAssert() => ParseComptimeAssert(),
        // 'comptime if' and 'comptime for'; 'comptime e;' is an
        // expression statement, as any other expression.
        TokenKind.Comptime when _buffer.Peek(1).TokenKind is TokenKind.If or TokenKind.For => ParseComptimeStatement(),
        // In a value block an 'if' may be an expression (the tail rule): the form without
        // braces, and the block form with its 'else' standing last — the block's value.
        TokenKind.If when _allowTail && IfIsExpression(0) => ParseExprStmt(),
        TokenKind.If => ParseIf(),
        TokenKind.While => ParseWhile(),
        TokenKind.Do => ParseDoWhile(),
        TokenKind.For => ParseForIn(),
        TokenKind.Break => ParseBreak(),
        TokenKind.Continue => ParseContinue(),
        TokenKind.Return => ParseReturn(),
        TokenKind.Yield => ParseYield(),
        TokenKind.Defer => ParseDefer(),
        TokenKind.Throw => ParseThrow(),
        // 'try {' is the block form; 'try f();' is an expression statement whose expression is
        // marked.
        TokenKind.Try when _buffer.Peek(1).TokenKind == TokenKind.LBrace => ParseTry(),
        TokenKind.Try when _buffer.Peek(1).TokenKind is TokenKind.Question or TokenKind.Exclamation
                           && _buffer.Peek(2).TokenKind == TokenKind.LBrace => ParseTryBlock(),
        TokenKind.Match => ParseMatchStmt(),
        _ => ParseExprStmt(),
    };

    /// <summary><c>try! { … }</c>, a block where an expression belongs: said once, and the block
    /// read as the block it is.</summary>
    private Stmt ParseTryBlock()
    {
        var kw = _buffer.Advance().Span;
        var sign = _buffer.Advance().Span;
        var keyword = Span.Union(kw, sign);
        ReportTryBlock(keyword, _sm.Slice(keyword).ToString());
        return ParseBlock();
    }

    /// <summary>'outer: while (…) { … }' — the label names the loop that follows it, and only a
    /// loop. On anything else the label is reported and the statement parsed as written, so one
    /// misplaced label yields one diagnostic rather than a cascade.</summary>
    private Stmt ParseLabeled()
    {
        var nameTok = _buffer.Advance(); // IDENTIFIER
        _buffer.Advance();               // ':'
        var label = _sm.Slice(nameTok.Span).ToString();
        var start = nameTok.Span;
        // The label is in scope in the loop's body, where a 'break' reads the name as it.
        _loopLabels.Add(label);
        try
        {
            switch (_buffer.Current.TokenKind)
            {
                case TokenKind.While:
                {
                    var w = (WhileStmt)ParseWhile();
                    return w with { Label = label, LabelSpan = nameTok.Span, Span = Span.Union(start, w.Span) };
                }
                case TokenKind.Do:
                {
                    var d = (DoWhileStmt)ParseDoWhile();
                    return d with { Label = label, LabelSpan = nameTok.Span, Span = Span.Union(start, d.Span) };
                }
                case TokenKind.For:
                {
                    var f = (ForInStmt)ParseForIn();
                    return f with { Label = label, LabelSpan = nameTok.Span, Span = Span.Union(start, f.Span) };
                }
                case TokenKind.Identifier when IsLoopAhead(0):
                    return LoopStatement(ParseLoop(label, nameTok.Span));
                default:
                    _de.Report("LYR-PAR0046", Severity.Error, nameTok.Span,
                        $"a label names a loop: expected 'while', 'do', 'for' or 'loop' after '{label}:'");
                    return ParseStmt();
            }
        }
        finally { _loopLabels.RemoveAt(_loopLabels.Count - 1); }
    }

    /// <summary>
    /// A local <c>fn</c>: a named closure — captures as a lambda's, a
    /// call of itself in its body. Written as the binding it is (<see cref="BindingStmt.LocalFunction"/>):
    /// the function's type, a lambda of its parameters and body. No type parameters — a closure is
    /// one function —, no default and no variadic parameter; a body of its own, out of reach of
    /// the loops around it.
    /// </summary>
    private Stmt ParseLocalFunction()
    {
        var start = _buffer.Current.Span;
        var fn = OutsideLoops(() => ParseFunctionDecl(VisibilityWord.None, start));
        // refused whole: its type parameters would name nothing in the binding it becomes
        if (fn.Generics.Length > 0)
        {
            _de.Report("LYR-PAR0060", Severity.Error, fn.NameSpan,
                $"a local function takes no type parameters — '{fn.Name}' is one closure, not one per type");
            return new Block([], fn.Span);
        }
        foreach (var p in fn.Parameters)
            if (p.Default is not null || p.IsParams)
                _de.Report("LYR-PAR0060", Severity.Error, p.Span,
                    $"a local function's parameter has no default and is no variadic one: '{p.Name}'");
        if (fn.Body is null)
            _de.Report("LYR-PAR0060", Severity.Error, fn.Span, $"a local function has a body: '{fn.Name}'");
        var body = fn.Body ?? new Block([], fn.Span);
        var returns = fn.ReturnType ?? new NamedType(["void"], [], fn.NameSpan) { NameSpan = fn.NameSpan };
        var type = new FunctionType([.. fn.Parameters.Select(p => p.Type)], returns, fn.Span) { Throws = fn.Throws };
        var lambda = new LambdaExpr([.. fn.Parameters.Select(p => new LambdaParam(p.Name, p.Type, p.Span) { NameSpan = p.NameSpan })],
            // from the name on: the parameters lie within the lambda, the binding (from 'fn') does not
            fn.ReturnType, body, Span.Union(fn.NameSpan, body.Span));
        return new BindingStmt(false, fn.Name, type, lambda, fn.Span) { NameSpan = fn.NameSpan, LocalFunction = true };
    }

    /// <summary>A block-scoped <c>import</c> inside a statement block.</summary>
    private Stmt ParseLocalImport(VisibilityWord word, Span start)
    {
        var import = (ImportDecl)ParseImport(word, _buffer.Current.Span);
        return new ImportStmt(import, Span.Union(start, import.Span));
    }

    private Stmt ParseLocalVisibilityImport()
    {
        var word = _buffer.Advance();
        _de.Report("LYR-PAR0053", Severity.Error, word.Span,
            $"a local import cannot carry '{_sm.Slice(word.Span)}' — remove '{_sm.Slice(word.Span)}' or move it to the top of the module");
        return ParseLocalImport(VisibilityWord.None, word.Span);
    }

    /// <summary>The labels of the loops around what is being parsed, innermost last: a name after
    /// 'break' is a label exactly when one of them is it.</summary>
    private readonly List<string> _loopLabels = new();

    /// <summary>A lambda's body: a function of its own, out of reach of the loops around the lambda
    /// — their labels name nothing in it, and a name after 'break' there is a value.</summary>
    private T OutsideLoops<T>(Func<T> parse)
    {
        var around = _loopLabels.ToArray();
        _loopLabels.Clear();
        try { return parse(); }
        finally { _loopLabels.Clear(); _loopLabels.AddRange(around); }
    }

    /// <summary>Does 'loop' with its brace start <paramref name="at"/> tokens ahead?</summary>
    private bool IsLoopAhead(int at)
    {
        var token = at == 0 ? _buffer.Current : _buffer.Peek(at);
        return token.TokenKind == TokenKind.Identifier && _sm.Slice(token.Span).ToString() == "loop"
               && _buffer.Peek(at + 1).TokenKind == TokenKind.LBrace;
    }

    /// <summary>'loop { … }': the block, again and again until a 'break' leaves it.</summary>
    private LoopExpr ParseLoop(string? label, Span labelSpan)
    {
        var kw = _buffer.Advance(); // 'loop'
        var body = ParseBlock();
        return new LoopExpr(body, Span.Union(label is null ? kw.Span : labelSpan, body.Span))
            { Label = label, LabelSpan = labelSpan };
    }

    /// <summary>A loop at the start of a statement is the statement, with no ';' after its block
    /// — and, standing last in a value block, that block's value (the tail rule).</summary>
    private Stmt LoopStatement(LoopExpr loop) =>
        AtTail() ? new TailExprStmt(loop, loop.Span) : new ExprStmt(loop, loop.Span);

    /// <summary>
    /// Does the statement just parsed stand LAST in a value block, with no ';' behind it? Then it
    /// is the block's value (Rust's rule): an 'if' with its
    /// 'else', a 'match' and a 'loop' are worth what their expression forms are worth. In the
    /// middle of the block they are statements, and so is each of them in a statement block.
    /// </summary>
    private bool AtTail() => _allowTail && (_buffer.Check(TokenKind.RBrace) || (_tailAtEnd && _buffer.AtEnd));

    /// <summary>Set by <see cref="ParseStatements"/>: the text ends where a value block would close, so
    /// a last expression without its ';' is the tail there too.</summary>
    private bool _tailAtEnd;

    private Stmt ParseMatchStmt()
    {
        var kw = _buffer.Advance(); // 'match'
        var (scrutinee, arms, end) = ParseMatchCore();
        var span = Span.Union(kw.Span, end);
        return AtTail() ? new TailExprStmt(new MatchExpr(scrutinee, arms, span), span) : new MatchStmt(scrutinee, arms, span);
    }

    /// <summary>
    /// The body of <c>if</c>, <c>else</c>, <c>while</c>, <c>do</c> and <c>for</c>: a block,
    /// always. A statement written without the braces is refused once, with the form, and read as
    /// the block it belongs in — "expected '}'" behind it was the same mistake said again.
    /// </summary>
    private Block ParseBody(string keyword)
    {
        if (_buffer.Check(TokenKind.LBrace)) return ParseBlock();
        var at = _buffer.Current.Span;
        var before = _de.Count;
        var single = ParseStmt();
        var whole = Span.Union(at, single.Span);
        // The fix wraps what was read: offered only where reading it said nothing more, so the
        // braces are the whole repair and the statement is then the one that was written.
        DiagnosticNote[] notes = _de.Count == before
            ? [DiagnosticNote.Suggest("write it in braces", new Replacement(whole, $"{{ {_sm.Slice(whole).ToString()} }}", Applicability.Safe))]
            : [];
        _de.Report(new Diagnostic("LYR-PAR0017", Severity.Error, at,
            $"the body of '{keyword}' is a block — write '{keyword} {(keyword is "do" or "else" ? "" : "(…) ")}{{ … }}', braces even around one statement",
            notes));
        return new Block([single], whole);
    }

    /// <summary>A block; with <paramref name="valueBlock"/> one in value position — a match arm,
    /// a lambda body, a clause of a 'try' expression, a branch of an 'if' expression, the right
    /// of '??' — whose last statement may be a tail without ';': an expression, or an 'if', a
    /// 'match' or a 'loop'. The flag holds for the block's OWN statements only: a
    /// nested statement block resets it, so a tail can stand exactly where its value has
    /// somewhere to go.</summary>
    private Block ParseBlock(bool valueBlock = false)
    {
        var open = _buffer.Expect(TokenKind.LBrace, "LYR-PAR0017", "expected '{' to open block");
        return ParseBlockRest(open, valueBlock);
    }

    /// <summary>The statements of a block whose <c>{</c> the caller has consumed, up to and
    /// including its <c>}</c>.</summary>
    private Block ParseBlockRest(Token open, bool valueBlock)
    {
        var stmts = new List<Stmt>();
        var savedTail = _allowTail;
        _allowTail = valueBlock;
        // A block is a delimiter, as ParseSubExpr's are: its statements decide for themselves
        // where a struct initializer may stand — also in a trailing lambda at the start of a
        // statement, whose ban must not reach into the lambda's body.
        var savedStructInit = _allowStructInit;
        _allowStructInit = true;
        while (!_buffer.Check(TokenKind.RBrace) && !_buffer.AtEnd)
        {
            // An empty statement: allowed, and nothing is kept of it, so the formatter drops it.
            if (_buffer.Match(TokenKind.Semicolon)) continue;
            var before = _buffer.Position;
            stmts.Add(ParseStmt());
            if (_buffer.Position == before && !_buffer.AtEnd)
                _buffer.Advance(); // force progress, so an unconsumed token cannot loop forever
        }
        var close = _buffer.Expect(TokenKind.RBrace, "LYR-PAR0018", "expected '}' to close block");
        _allowTail = savedTail;
        _allowStructInit = savedStructInit;
        return new Block(stmts.ToArray(), Span.Union(open.Span, close.Span));
    }

    /// <summary><c>unsafe { … }</c>: a block whose word lets <c>std.ffi</c>'s memory operations be
    /// called within it; nothing else about it differs.</summary>
    private Stmt ParseUnsafe()
    {
        var word = _buffer.Advance().Span;
        _unsafeBlocks++;
        Block block;
        try { block = ParseBlock(); }
        finally { _unsafeBlocks--; }
        return block with { Unsafe = word, Span = Span.Union(word, block.Span) };
    }

    /// <summary>
    /// <c>using let f = open(p);</c>: a binding whose value
    /// is closed when its scope is left — on every way out but a panic, in the scope's one LIFO list
    /// with the <c>defer</c>s. The parser writes that close beside the binding as the
    /// <c>defer try f.close();</c> it is, at the keyword. One name and a value; a <c>let</c>, since
    /// <c>using var</c> could rebind the name and leave the first value open (LYR-PAR0052).
    /// </summary>
    private Stmt ParseUsing()
    {
        var kw = _buffer.Advance(); // 'using'
        var sawVar = _buffer.Check(TokenKind.Var);
        if (sawVar)
            _de.Report("LYR-PAR0052", Severity.Error, Span.Union(kw.Span, _buffer.Current.Span),
                "a resource binding is a 'let' — 'using var' could rebind it and leave the first value open");
        var parsed = ParseBinding();
        if (parsed is not BindingStmt { Initializer: not null } binding)
        {
            if (!sawVar)
                _de.Report("LYR-PAR0052", Severity.Error, Span.Union(kw.Span, parsed.Span),
                    "'using' binds one name to a value — 'using let f = open(p);'");
            return parsed;
        }
        var at = kw.Span;
        var close = new CallExpr(
            new MemberExpr(new IdentifierExpr(binding.Name, at), "close", false, at) { MemberSpan = default },
            [], at);
        var cleanup = new DeferStmt(new ExprStmt(new TryExpr(close, at) { KeywordSpan = at }, at), at);
        return binding with { IsMutable = false, Span = Span.Union(kw.Span, binding.Span), Cleanup = cleanup };
    }

    /// <summary>Whether <c>const</c> starts a declaration here: the word, and a name after it. It is a
    /// word of its own nowhere else, so a name <c>const</c> stays a name.</summary>
    private bool AtConstDeclaration() => AtContextual("const") && _buffer.Peek(1).TokenKind == TokenKind.Identifier;

    /// <summary><c>const Name [: Type] [= Expr];</c>: one name; an interface's requirement has no
    /// value.</summary>
    private BindingStmt ParseConst()
    {
        var kw = _buffer.Advance(); // contextual 'const'
        var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0020",
            $"expected the constant's name, got {Shown(_buffer.Current)}");
        TypeNode? type = _buffer.Match(TokenKind.Colon) ? ParseType() : null;
        Expr? init = _buffer.Match(TokenKind.Equal) ? ParseExpr(0) : null;
        var semi = ExpectSemicolon();
        _readConst = true;
        return new BindingStmt(false, _sm.Slice(nameTok.Span).ToString(), type, init,
            Span.Union(kw.Span, semi.Span)) { NameSpan = nameTok.Span, KeywordSpan = kw.Span, IsConst = true };
    }

    private Stmt ParseBinding()
    {
        if (AtConstDeclaration()) return ParseConst();
        var kw = _buffer.Advance(); // let / var
        var isMutable = kw.TokenKind == TokenKind.Var;

        // 'let (a, b) = …' — destructuring. The parenthesis decides, and at this position it can
        // introduce nothing else: a binding name is an identifier.
        if (_buffer.Check(TokenKind.LParen)) return ParseDestructuring(kw, isMutable);

        // 'let [a, b] = …': a bracket where a name stands opens an array pattern.
        if (_buffer.Check(TokenKind.LBracket)) return ParseLetPattern(kw, isMutable);

        // 'let Circle(r) = …', 'let Point { x, y } = …', 'let Shape.Empty = …': a name followed
        // by '(', '{' or '.' opens a pattern, never a binding — a binding name is followed by
        // ':', '=' or ';'.
        if (_buffer.Check(TokenKind.Identifier)
            && _buffer.Peek(1).TokenKind is TokenKind.LParen or TokenKind.LBrace or TokenKind.Dot)
            return ParseLetPattern(kw, isMutable);

        // 'let .Num(n) = …': the dotted variant of the initializer's enum is a pattern
        // as well; a binding name never starts with a dot.
        if (_buffer.Check(TokenKind.Dot) && _buffer.Peek(1).TokenKind == TokenKind.Identifier)
            return ParseLetPattern(kw, isMutable);

        var nameTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0020",
            $"expected binding name, got {Shown(_buffer.Current)}");
        TypeNode? type = _buffer.Match(TokenKind.Colon) ? ParseType() : null;
        Expr? init = _buffer.Match(TokenKind.Equal) ? ParseExpr(0) : null;

        // 'let x = opt else { return; };' — the plain name is a pattern too, and the 'else'
        // makes it a let-else. An if-expression initializer has already consumed its own
        // 'else', so the one seen here is unambiguous.
        if (init is not null && _buffer.Check(TokenKind.Else))
        {
            _buffer.Advance();
            var elseBlock = ParseBlock();
            var end = ExpectSemicolon();
            return new LetPatternStmt(isMutable, new BindingPattern(_sm.Slice(nameTok.Span).ToString(), nameTok.Span),
                type, init, elseBlock, Span.Union(kw.Span, end.Span));
        }

        var semi = ExpectSemicolon();
        return new BindingStmt(isMutable, _sm.Slice(nameTok.Span).ToString(), type, init,
            Span.Union(kw.Span, semi.Span)) { NameSpan = nameTok.Span, KeywordSpan = kw.Span };
    }

    /// <summary>
    /// <c>let Pattern [: Type] = Expr [else Block];</c> — a binding through any pattern. The
    /// else block is what makes a pattern that can fail legal here; whether it is needed is the
    /// sema's question (LYR-SEM0098), the grammar takes both forms.
    /// </summary>
    private Stmt ParseLetPattern(Token kw, bool isMutable)
    {
        var pattern = ParseOrPattern();
        TypeNode? type = _buffer.Match(TokenKind.Colon) ? ParseType() : null;
        if (!_buffer.Match(TokenKind.Equal))
        {
            _de.Report("LYR-PAR0020", Severity.Error, _buffer.Current.Span,
                "a pattern binding needs an initializer ('let Circle(r) = …;')");
            var bad = ExpectSemicolon();
            return new LetPatternStmt(isMutable, pattern, type, new ErrorExpr(bad.Span), null,
                Span.Union(kw.Span, bad.Span));
        }
        var init = ParseExpr(0);
        Block? elseBlock = _buffer.Match(TokenKind.Else) ? ParseBlock() : null;
        var semi = ExpectSemicolon();
        return new LetPatternStmt(isMutable, pattern, type, init, elseBlock, Span.Union(kw.Span, semi.Span));
    }

    /// <summary>
    /// The condition of an <c>if</c> or a <c>while</c>: an expression, or <c>let Pattern = Expr</c>.
    /// Unambiguous, because <c>let</c> is a keyword and begins no expression.
    /// </summary>
    private Expr ParseCondition()
    {
        if (!_buffer.Check(TokenKind.Let)) return ParseExpr(0);
        var kw = _buffer.Advance();
        var pattern = ParseOrPattern();
        _buffer.Expect(TokenKind.Equal, "LYR-PAR0020", "expected '=' after the pattern of a 'let' condition");
        var init = ParseExpr(0);
        return new LetCondExpr(pattern, init, Span.Union(kw.Span, init.Span));
    }

    /// <summary>
    /// <c>let (a, b) = pair;</c>
    ///
    /// <para>The pattern is parsed as an ordinary tuple pattern — the same one a
    /// <c>match</c> arm uses. Whatever holds there holds here: nested
    /// pattern uses, with <c>_</c> as a placeholder, and the arity has to match.</para>
    /// </summary>
    private Stmt ParseDestructuring(Token kw, bool isMutable)
    {
        // ParseOrPattern rather than ParsePattern: the latter is the test entry point and requires
        // the file to end after it.
        var pattern = ParseOrPattern();
        if (pattern is not TuplePattern tuple)
        {
            _de.Report("LYR-PAR0020", Severity.Error, pattern.Span,
                "a destructuring binding needs a tuple pattern like '(a, b)'");
            tuple = new TuplePattern([], pattern.Span);
        }

        TypeNode? type = _buffer.Match(TokenKind.Colon) ? ParseType() : null;

        // The initializer is required: without it there would be nothing to take apart, and the
        // definite-assignment analysis would have to track several names without a value.
        if (!_buffer.Match(TokenKind.Equal))
        {
            _de.Report("LYR-PAR0020", Severity.Error, _buffer.Current.Span,
                "a destructuring binding needs an initializer ('let (a, b) = …;')");
            var bad = ExpectSemicolon();
            return new DestructuringStmt(isMutable, tuple, type, new ErrorExpr(bad.Span),
                Span.Union(kw.Span, bad.Span));
        }

        var init = ParseExpr(0);
        var semi = ExpectSemicolon();
        return new DestructuringStmt(isMutable, tuple, type, init, Span.Union(kw.Span, semi.Span));
    }

    private Stmt ParseIf()
    {
        var kw = _buffer.Advance(); // if
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'if'");
        var cond = ParseCondition();
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after if-condition");
        var then = ParseBody("if");

        Stmt? elseBranch = null;
        var end = then.Span;
        if (_buffer.Match(TokenKind.Else))
        {
            elseBranch = _buffer.Check(TokenKind.If) ? ParseIf() : ParseBody("else"); // else-if kettet
            end = elseBranch.Span;
        }
        return new IfStmt(cond, then, elseBranch, Span.Union(kw.Span, end));
    }

    /// <summary>
    /// <c>comptime if (c) { … } else { … }</c> and <c>comptime for (x in w) { … }</c>:
    /// the condition, or the value walked, becomes a <c>comptime</c> site; the rest
    /// is the <c>if</c> or the <c>for</c> it was — checked whole, then its branch chosen or its
    /// rounds unrolled where it is lowered. An <c>else if</c> after it chooses at compile time
    /// too: one chain, one kind of choice.
    /// </summary>
    private Stmt ParseComptimeStatement()
    {
        var kw = _buffer.Advance(); // comptime
        return _buffer.Check(TokenKind.If)
            ? ComptimeIf((IfStmt)ParseIf(), kw.Span)
            : ParseForIn() is ForInStmt f
                ? f with { Iterable = new ComptimeExpr(f.Iterable, f.Iterable.Span), Comptime = true, Span = Span.Union(kw.Span, f.Span) }
                : throw new InvalidOperationException("a 'for' parsed as no for statement");
    }

    private bool AtComptimeAssert() =>
        _buffer.Check(TokenKind.Comptime) && _buffer.Peek(1).TokenKind == TokenKind.Identifier
        && _sm.Slice(_buffer.Peek(1).Span).SequenceEqual("assert") && _buffer.Peek(2).TokenKind == TokenKind.LParen;

    /// <summary><c>comptime assert(condition, "text");</c> — a statement and a member, no
    /// expression, with both arguments.</summary>
    private ComptimeAssertStmt ParseComptimeAssert()
    {
        var kw = _buffer.Advance(); // comptime
        _buffer.Advance();          // assert
        _buffer.Advance();          // (
        var condition = ParseExpr(0);
        Expr? text = null;
        if (_buffer.Match(TokenKind.Comma))
        {
            text = ParseExpr(0);
            _buffer.Match(TokenKind.Comma);
        }
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0068", "'comptime assert' takes a condition and a text, then ')'");
        var semi = ExpectSemicolon();
        if (text is not StringLiteralExpr literal)
        {
            if (text is not ErrorExpr)
                _de.Report("LYR-PAR0068", Severity.Error, text?.Span ?? condition.Span,
                    "'comptime assert' takes a condition and a text, the text written as a string literal");
            literal = new StringLiteralExpr("", text?.Span ?? condition.Span);
        }
        return new ComptimeAssertStmt(new ComptimeExpr(condition, condition.Span) { AssertText = literal.Value }, literal,
            Span.Union(kw.Span, semi.Span));
    }

    /// <summary>A chain of <c>if</c>s as one compile-time choice. A <c>let</c> condition binds a
    /// value of the run and stays as written, for the checker to refuse.</summary>
    private static IfStmt ComptimeIf(IfStmt s, Span? keyword) => s with
    {
        Condition = s.Condition is LetCondExpr ? s.Condition : new ComptimeExpr(s.Condition, s.Condition.Span),
        Else = s.Else is IfStmt next ? ComptimeIf(next, null) : s.Else,
        Comptime = true,
        Span = keyword is { } at ? Span.Union(at, s.Span) : s.Span,
    };

    /// <summary>
    /// Is the 'if' <paramref name="at"/> tokens ahead — the start of a statement in a value block
    /// — an EXPRESSION? Two shapes are: the form without braces, 'if (c) a else b', which is a
    /// statement nowhere; and the block form whose chain ends in an 'else' and which
    /// stands last in the block — the block's value.
    ///
    /// <para>A statement, as in every other block: an 'if' without a final 'else' (it gives no
    /// value on the other path), and one with more of the block behind it.</para>
    ///
    /// <para>A token scan, as the other lookaheads are: nothing is parsed twice and nothing is
    /// reported.</para>
    /// </summary>
    private bool IfIsExpression(int at)
    {
        var i = at; // at the 'if'
        while (true)
        {
            if (_buffer.Peek(i + 1).TokenKind != TokenKind.LParen) return false;
            i = AfterGroup(i + 1);
            if (i < 0) return false;
            if (_buffer.Peek(i).TokenKind != TokenKind.LBrace) return true;   // 'if (c) a else b'
            i = AfterGroup(i);
            if (i < 0 || _buffer.Peek(i).TokenKind != TokenKind.Else) return false; // no 'else': a statement
            i++;
            if (_buffer.Peek(i).TokenKind == TokenKind.If) continue;          // 'else if': the chain goes on
            if (_buffer.Peek(i).TokenKind != TokenKind.LBrace) return true;   // 'else b': an expression's
            i = AfterGroup(i);
            return i >= 0 && _buffer.Peek(i).TokenKind == TokenKind.RBrace;
        }
    }

    /// <summary>The offset behind the group opening <paramref name="i"/> tokens ahead — past its
    /// matching ')', ']' or '}' — or -1 where the input ends first.</summary>
    private int AfterGroup(int i)
    {
        var depth = 0;
        for (; ; i++)
        {
            switch (_buffer.Peek(i).TokenKind)
            {
                case TokenKind.LParen or TokenKind.LBracket or TokenKind.LBrace:
                    depth++;
                    break;
                case TokenKind.RParen or TokenKind.RBracket or TokenKind.RBrace:
                    if (--depth <= 0) return i + 1;
                    break;
                case TokenKind.Eof:
                    return -1;
            }
        }
    }

    private Stmt ParseWhile()
    {
        var kw = _buffer.Advance(); // while
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'while'");
        var cond = ParseCondition();
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after while-condition");
        var body = ParseBody("while");
        return new WhileStmt(cond, body, Span.Union(kw.Span, body.Span));
    }

    private Stmt ParseDoWhile()
    {
        var kw = _buffer.Advance(); // do
        var body = ParseBody("do");
        _buffer.Expect(TokenKind.While, "LYR-PAR0022", "expected 'while' after do-block");
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'while'");
        var cond = ParseExpr(0);
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after while-condition");
        var semi = ExpectSemicolon();
        return new DoWhileStmt(body, cond, Span.Union(kw.Span, semi.Span));
    }

    private Stmt ParseForIn()
    {
        var kw = _buffer.Advance(); // for
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'for'");

        // 'for ((k, v) in …)': a parenthesis where the name stands opens a pattern — the
        // element is taken apart at the top of every iteration. Only names stood here before,
        // so the form is free.
        if (_buffer.Check(TokenKind.LParen))
        {
            var patternStart = new Span(_buffer.Current.Span.File,
                _buffer.Current.Span.Start, _buffer.Current.Span.Start); // no name: an empty span
            var pattern = ParseTuplePattern();
            _buffer.Expect(TokenKind.In, "LYR-PAR0021", "expected 'in' in for-loop");
            var patternIter = ParseExpr(0);
            _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after for-loop header");
            var patternBody = ParseBody("for");
            return new ForInStmt("_", patternIter, patternBody, Span.Union(kw.Span, patternBody.Span))
                { NameSpan = patternStart, Pattern = pattern };
        }

        var varTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0020",
            $"expected loop variable, got {Shown(_buffer.Current)}");
        _buffer.Expect(TokenKind.In, "LYR-PAR0021", "expected 'in' in for-loop");
        var iter = ParseExpr(0);
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after for-loop header");
        var body = ParseBody("for");
        return new ForInStmt(_sm.Slice(varTok.Span).ToString(), iter, body, Span.Union(kw.Span, body.Span))
            { NameSpan = varTok.Span };
    }

    private Stmt ParseBreak()
    {
        var kw = _buffer.Advance();
        // 'break', 'break outer', 'break value', 'break outer value': a name is the label
        // when a loop around the 'break' carries it, and the value's beginning otherwise —
        // 'break (x);' is a value whatever 'x' names.
        string? label = null;
        Span labelSpan = default;
        if (_buffer.Check(TokenKind.Identifier) && _loopLabels.Contains(_sm.Slice(_buffer.Current.Span).ToString()))
        {
            var tok = _buffer.Advance();
            label = _sm.Slice(tok.Span).ToString();
            labelSpan = tok.Span;
        }
        var value = _buffer.Check(TokenKind.Semicolon) ? null : ParseExpr(0);
        var semi = ExpectSemicolon();
        return new BreakStmt(Span.Union(kw.Span, semi.Span)) { Label = label, LabelSpan = labelSpan, Value = value };
    }

    private Stmt ParseContinue()
    {
        var kw = _buffer.Advance();
        var (label, labelSpan) = ParseOptionalLabel();
        var semi = ExpectSemicolon();
        return new ContinueStmt(Span.Union(kw.Span, semi.Span)) { Label = label, LabelSpan = labelSpan };
    }

    /// <summary>'break outer;' — the identifier, when one stands before the ';'.</summary>
    private (string? label, Span span) ParseOptionalLabel()
    {
        if (!_buffer.Check(TokenKind.Identifier)) return (null, default);
        var tok = _buffer.Advance();
        return (_sm.Slice(tok.Span).ToString(), tok.Span);
    }

    private Stmt ParseReturn()
    {
        var kw = _buffer.Advance();
        Expr? value = _buffer.Check(TokenKind.Semicolon) ? null : ParseExpr(0);
        var semi = ExpectSemicolon();
        return new ReturnStmt(value, Span.Union(kw.Span, semi.Span));
    }

    private Stmt ParseYield()
    {
        var kw = _buffer.Advance();
        Expr? value = _buffer.Check(TokenKind.Semicolon) ? null : ParseExpr(0);
        var semi = ExpectSemicolon();
        return new YieldStmt(value, Span.Union(kw.Span, semi.Span));
    }

    // resume is an expression; 'resume co;' runs as an ExprStmt through ParseExprStmt.

    private Stmt ParseDefer()
    {
        var kw = _buffer.Advance();
        Stmt body;
        if (_buffer.Check(TokenKind.LBrace))
        {
            body = ParseBlock();
        }
        else
        {
            var expr = ParseExpr(0);
            var semi = ExpectSemicolon();
            body = new ExprStmt(expr, Span.Union(expr.Span, semi.Span));
        }
        return new DeferStmt(body, Span.Union(kw.Span, body.Span));
    }

    private Stmt ParseThrow()
    {
        var kw = _buffer.Advance();
        var value = ParseExpr(0);
        // 'throw e' as the tail of a value block: the arm's value is 'never' (§6.9), and the
        // block diverges — the same thing 'throw e;' says, in the position a tail stands in.
        if (AtTail())
        {
            var span = Span.Union(kw.Span, Whole(value));
            return new TailExprStmt(new ThrowExpr(value, span), span);
        }
        var semi = ExpectSemicolon();
        return new ThrowStmt(value, Span.Union(kw.Span, semi.Span));
    }

    private Stmt ParseTry()
    {
        var kw = _buffer.Advance(); // try
        var body = ParseBlock();
        var catches = new List<CatchClause>();
        while (_buffer.Check(TokenKind.Catch))
            catches.Add(ParseCatch());
        // A block without a clause is the sema's to refuse (SEM0036): one rule, one diagnostic.
        var end = catches.Count > 0 ? catches[^1].Span : body.Span;
        return new TryStmt(body, catches.ToArray(), Span.Union(kw.Span, end));
    }

    /// <summary>A clause: <c>catch (e: T) { … }</c>. In the expression form the body is a
    /// value block, or an expression standing for one — <c>catch (e) v</c> is <c>catch (e) { v }</c>
    /// with the braces left off.</summary>
    private CatchClause ParseCatch(bool expressionForm = false)
    {
        var kw = _buffer.Advance(); // catch
        _buffer.Expect(TokenKind.LParen, "LYR-PAR0019", "expected '(' after 'catch'");
        // CatchBinding: '_' | IDENTIFIER ':' TypeExpr | IDENTIFIER 'in' TypeList | IDENTIFIER
        // ('_' is an identifier)
        var idTok = _buffer.Expect(TokenKind.Identifier, "LYR-PAR0020",
            $"expected catch binding, got {Shown(_buffer.Current)}");
        var text = _sm.Slice(idTok.Span).ToString();
        string? name = text == "_" ? null : text; // '_' binds nothing
        TypeNode? type = null;
        TypeNode[] set = [];
        var colonAt = _buffer.Current.Span;
        if (_buffer.Match(TokenKind.Colon))
        {
            type = ParseType();
            // 'catch (e: A, B)' meant the set form: said so, and read as it.
            if (_buffer.Check(TokenKind.Comma) || _buffer.Check(TokenKind.Pipe))
            {
                set = ParseCaughtList(type, colon: true, colonAt);
                type = null;
            }
        }
        else if (_buffer.Match(TokenKind.In)) set = ParseCaughtSet();
        _buffer.Expect(TokenKind.RParen, "LYR-PAR0008", "expected ')' after catch binding");
        if (expressionForm && !_buffer.Check(TokenKind.LBrace))
        {
            // A value position: a struct initializer may stand here, as on the right of an '='.
            var value = ParseSubExpr();
            var tail = new Block([new TailExprStmt(value, Whole(value))], Whole(value));
            return new CatchClause(name, type, tail, Span.Union(kw.Span, Whole(value)))
                { NameSpan = idTok.Span, ExpressionBody = true, BindingTypes = set };
        }
        var body = ParseBlock(valueBlock: expressionForm);
        return new CatchClause(name, type, body, Span.Union(kw.Span, body.Span))
            { NameSpan = idTok.Span, BindingTypes = set };
    }

    /// <summary>The types after a clause's <c>in</c>: one type, or a bracketed
    /// list — the list rule, as for <c>throws</c>.</summary>
    private TypeNode[] ParseCaughtSet()
    {
        if (!_buffer.Check(TokenKind.LBracket))
        {
            var first = ParseType();
            return _buffer.Check(TokenKind.Comma) || _buffer.Check(TokenKind.Pipe)
                ? ParseCaughtList(first, colon: false, default) : [first];
        }
        var open = _buffer.Advance();
        var listed = new List<TypeNode>();
        while (!_buffer.Check(TokenKind.RBracket) && !_buffer.AtEnd)
        {
            listed.Add(ParseType());
            if (!_buffer.Match(TokenKind.Comma)) break;
        }
        var close = _buffer.Expect(TokenKind.RBracket, "LYR-PAR0004", "expected ']' to close the caught types");
        if (listed.Count == 0)
            _de.Report("LYR-PAR0049", Severity.Error, Span.Union(open.Span, close.Span),
                "a 'catch' list names its types — 'catch (e)' is the clause that takes everything");
        return listed.ToArray();
    }

    /// <summary>Several caught types without the brackets: the list rule's error, with the form to
    /// write, parsed as the set they meant.</summary>
    private TypeNode[] ParseCaughtList(TypeNode first, bool colon, Span colonAt)
    {
        var types = new List<TypeNode> { first };
        while (_buffer.Match(TokenKind.Comma) || _buffer.Match(TokenKind.Pipe)) types.Add(ParseType());
        var written = string.Join(", ", types.Select(t => _sm.Slice(t.Span).ToString()));
        var all = Span.Union(first.Span, types[^1].Span);
        _de.Report(new Diagnostic("LYR-PAR0049", Severity.Error, all, colon
            ? $"several caught types are the set form — write 'in [{written}]'"
            : $"several caught types are a list — write 'in [{written}]'",
            [DiagnosticNote.Suggest("write the list", colon
                ? new Replacement(Span.Union(colonAt, all), $" in [{written}]", Applicability.Safe)
                : new Replacement(all, $"[{written}]", Applicability.Safe))]));
        return types.ToArray();
    }

    private Stmt ParseExprStmt()
    {
        // No struct initializer at the start of a statement: 'Foo { … };' would otherwise be
        // ambiguous with a block. In value positions (bindings, arguments) it stays allowed.
        var saved = _allowStructInit;
        _allowStructInit = false;
        var expr = ParseExpr(0);
        _allowStructInit = saved;
        // In a value block an expression followed by the closing brace is the block's tail: the
        // one place a missing ';' is not an error (it was one before 4.5, so nothing changes
        // meaning). A tail struct initializer needs parentheses, like any statement-first one.
        //
        // BEFORE the trailing-lambda rule below, because it is the narrower question: '_allowTail'
        // holds only inside a value block, and there the last expression IS the value — including
        // when it is written as a trailing lambda.
        if (AtTail())
            return new TailExprStmt(expr, Whole(expr));

        // 'xs.forEach { println(it); }' — a statement that ends in a trailing lambda's '}'
        // needs no ';', as a block arm of a match needs no ','. One may still stand there.
        if ((expr is CallExpr { Arguments: [.., LambdaExpr { Form: LambdaForm.Trailing }] } || expr is MacroCallExpr { Trailing: not null } || expr is SpliceExpr) && !_buffer.Check(TokenKind.Semicolon))
            return new ExprStmt(expr, Whole(expr));

        var semi = ExpectSemicolon();
        return new ExprStmt(expr, Span.Union(expr.Span, semi.Span));
    }

    private Token ExpectSemicolon(string message = "expected ';'")
    {
        if (_buffer.Check(TokenKind.Semicolon)) return _buffer.Advance();
        var prev = _buffer.Previous;
        var anchor = new Span(prev.Span.File, prev.Span.End, prev.Span.End);
        var cur = _buffer.Current;
        var unambiguous = cur.TokenKind is TokenKind.Eof or TokenKind.RBrace
            or TokenKind.Let or TokenKind.Var or TokenKind.Return or TokenKind.If
            or TokenKind.While or TokenKind.Do or TokenKind.For or TokenKind.Match
            or TokenKind.Break or TokenKind.Continue or TokenKind.Throw or TokenKind.Defer
            or TokenKind.Fn or TokenKind.Struct or TokenKind.Class
            or TokenKind.Enum or TokenKind.Interface or TokenKind.Extend or TokenKind.Pub
            or TokenKind.Private or TokenKind.Internal or TokenKind.Import
            || (cur.TokenKind == TokenKind.Identifier && (AtContextual("using") || AtContextual("mod") || AtContextual("type") || AtContextual("opaque") || AtContextual("union") || AtContextual("bits")))
            || (prev.Span.File == cur.Span.File && _sm.LocateEnd(prev.Span).Line < _sm.LocateStart(cur.Span).Line);
        // no change where the line is broken already: what follows such an error is read by
        // recovery, and a ';' there repairs nothing ('P { x 1 }' would get one before its '}')
        if (unambiguous && !BrokenOnLine(anchor))
        {
            _de.Report(new Diagnostic("LYR-PAR0016", Severity.Error, anchor, message,
                [DiagnosticNote.Suggest("insert ';'", new Replacement(anchor, ";", Applicability.Safe))]));
        }
        else
        {
            _de.Report("LYR-PAR0016", Severity.Error, anchor, message);
        }
        return new Token(TokenKind.Semicolon, anchor);
    }

    /// <summary>Whether a syntax error that carries no safe change stands on the line of
    /// <paramref name="at"/>, before it.</summary>
    private bool BrokenOnLine(Span at)
    {
        var line = _sm.LocateStart(at).Line;
        return _de.Diagnostics.Any(d => d.Severity == Severity.Error && d.Span.File == at.File && d.Span.Start <= at.Start
            && (d.Code.StartsWith("LYR-PAR", StringComparison.Ordinal) || d.Code.StartsWith("LYR-LEX", StringComparison.Ordinal))
            && !(d.Notes ?? []).Any(n => n.Fix is { Applicability: Applicability.Safe })
            && _sm.LocateStart(d.Span).Line == line);
    }
}
