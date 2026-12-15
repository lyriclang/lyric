using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// Marked propagation, a read-only pass after the checker:
///
/// <list type="bullet">
/// <item>every call of a throwing function stands under a <c>try</c> — a <c>try</c> expression,
/// or the body of a <c>try</c> block — of its own function context (<c>LYR-SEM0138</c>): the
/// propagation is seen where it happens;</item>
/// <item>every type a site may throw is covered by a <c>catch</c> of an enclosing block or by the
/// context's <c>throws</c> set (<c>LYR-SEM0034</c>) — a <c>throw</c> needs no mark, but the
/// same cover;</item>
/// <item>a <c>try</c> no error reaches is warned about (<c>LYR-SEM0139</c>): nothing under it
/// throws, or a <c>try</c> inside takes all of it — and so is a mark over what another
/// <c>try</c> marks already. An expression the checker refused may throw anything once it is
/// fixed, so a <c>try</c> over one is not warned about: its error says the one thing there is.</item>
/// </list>
///
/// <para>A mark to the right of an operator, <c>a() + try b() + c()</c>, covers by POSITION: from
/// its keyword to the end of the expression it stands in (<see cref="TryReach"/>). The tree does
/// not show that — the mark is a prefix of <c>b()</c> there — so such marks are kept beside the
/// frames, with what they cover, and a site asks them by where it stands.</para>
///
/// <para>A lambda is a context of its own — its body runs later, outside every <c>try</c> around
/// it — that throws what its type says: the set it writes or its position expects, or the one
/// read off its body. A global's initializer and a default have no handler at all. Coverage is the checker's question: an
/// element covers a thrown type when it IS the type, on the instance, or an interface the type
/// conforms to (<see cref="TypeChecker.ThrownCoveredBy"/>), asked in the module the site stands in.</para>
/// </summary>
internal sealed class ExceptionAnalyzer
{
    private readonly Compilation _comp;
    private readonly TypeResult _types;
    private readonly DiagnosticEngine _de;
    private readonly Func<LyrType, LyrType, ModuleSymbol?, bool> _covers;
    private readonly LyrType? _root; // std.core's Error; null without a standard library
    private readonly LyrType? _cancelled; // std.task's Cancelled; null without it

    /// <summary>The <c>try</c> a <c>using let</c> writes around its own close: the parser's, so a
    /// close that cannot throw is no mark the user could drop (no LYR-SEM0139).</summary>
    private TryExpr? _closing;

    /// <summary>One function context: the set it may throw, how a message names it, whether it
    /// can declare at all, and the <c>try</c>s open in it, innermost last.</summary>
    private sealed class Context(LyrType[] declared, string name, bool canDeclare)
    {
        /// <summary>The context this one stands in: a lambda's is the function around it.</summary>
        public Context? Outer { get; set; }

        public LyrType[] Declared { get; } = declared;
        public string Name { get; } = name;
        public bool CanDeclare { get; } = canDeclare;
        public List<Frame> Frames { get; } = new();

        /// <summary>The marks to the right of an operator met so far, each with a frame that
        /// notes whether a site stood in what it covers. The walk goes through an expression in
        /// the order it is written, so a mark is here before the sites behind it are asked.</summary>
        public List<(TryExpr Mark, Frame Frame)> Rightward { get; } = new();

        /// <summary>What the context walks: where an unmarked site looks for a mark that stands
        /// behind it in its expression.</summary>
        public Node? Body { get; init; }

        /// <summary>The program's <c>main</c>, where the context is its body: it covers
        /// <c>Cancelled</c> itself, as a generator's body does.</summary>
        public FunctionDecl? Entry { get; init; }

        /// <summary>The enclosing function declaration when analyzing a function body.</summary>
        public FunctionDecl? Owner { get; init; }
    }

    /// <summary>An open <c>try</c>: a mark over an expression, a block or an expression with its
    /// clauses, or a <c>try?</c> or <c>try!</c>, which takes every error itself. Reached when an
    /// error of a site under it gets that far — no <c>try</c> inside took it.</summary>
    private sealed class Frame(CatchClause[] catches, bool takesAll)
    {
        public CatchClause[] Catches { get; } = catches;
        public bool TakesAll { get; } = takesAll;
        public bool Reached { get; set; }

        /// <summary>Where the types that reach the frame are kept, for <see cref="Escaping"/>.</summary>
        public List<LyrType>? Kept { get; init; }

        /// <summary>Opened by a macro's own <c>try</c>, which the program does not see.</summary>
        public bool Expanded { get; init; }
    }

    private Context _context = new([], "the program", canDeclare: false);
    private ModuleSymbol? _module;

    public ExceptionAnalyzer(Compilation comp, TypeResult types, DiagnosticEngine de,
        Func<LyrType, LyrType, ModuleSymbol?, bool> covers, LyrType? root, LyrType? cancelled = null)
    {
        _root = root;
        _cancelled = cancelled;
        _comp = comp;
        _types = types;
        _de = de;
        _covers = covers;
    }

    /// <summary>
    /// What the sites under a try throw past every try inside it — what reaches the try's clauses.
    /// The analysis's own walk, under a frame that takes everything and keeps what
    /// reached it; the checker asks it while it checks the clauses, with the diagnostics muted —
    /// the analysis proper runs after the checker and reports.
    /// </summary>
    internal LyrType[] Escaping(Node tried, ModuleSymbol? module)
    {
        _module = module;
        var kept = new List<LyrType>();
        _context = new Context([], "the try", canDeclare: false);
        _context.Frames.Add(new Frame([], takesAll: true) { Kept = kept });
        if (tried is Stmt stmt) AnalyzeStmt(stmt);
        else if (tried is Expr expr) AnalyzeExpr(expr);
        return kept.ToArray();
    }

    public void Run()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            _module = module;
            foreach (var decl in _comp.AstOf(module).Declarations)
                AnalyzeDecl(decl);
        }
    }

    private void AnalyzeDecl(Decl decl)
    {
        switch (decl)
        {
            case FunctionDecl fn: AnalyzeFunction(fn); break;
            case StructDecl s: AnalyzeMembers(s.Members); break;
            case ClassDecl c: AnalyzeMembers(c.Members); break;
            case EnumDecl e:
                foreach (var f in e.Methods) AnalyzeFunction(f);
                AnalyzeMembers(e.Statics);
                break;
            case InterfaceDecl i: foreach (var f in i.Members) AnalyzeFunction(f); break; // default bodies
            case ExtendDecl x:
                foreach (var f in x.Methods) AnalyzeFunction(f);
                AnalyzeMembers(x.Statics);
                break;
            case GlobalBindingDecl { Binding.Initializer: { } init }:
                InContext(new Context([], "a global's initializer", canDeclare: false) { Body = init }, () => AnalyzeExpr(init));
                break;
        }
    }

    private void AnalyzeMembers(Decl[] members)
    {
        foreach (var m in members)
            switch (m)
            {
                case FunctionDecl f: AnalyzeFunction(f); break;
                case FieldDecl { Default: { } value }:
                    InContext(new Context([], "a field's default", canDeclare: false) { Body = value }, () => AnalyzeExpr(value));
                    break;
                case StaticBindingDecl { Binding.Initializer: { } init }:
                    InContext(new Context([], "a constant's initializer", canDeclare: false) { Body = init }, () => AnalyzeExpr(init));
                    break;
            }
    }

    private void AnalyzeFunction(FunctionDecl fn)
    {
        foreach (var p in fn.Parameters)
            if (p.Default is { } value)
                InContext(new Context([], "a parameter's default", canDeclare: false) { Body = value }, () => AnalyzeExpr(value));

        if (fn.Body is not { } body) return;
        InContext(new Context(BodyCovers(_types.DeclaredThrows(fn), CoroutineShape.IsCoroutine(fn)), $"'{fn.Name}'", canDeclare: true)
            {
                Body = body,
                Entry = IsEntry(fn) ? fn : null,
                Owner = fn,
            },
            () => AnalyzeStmt(body));
    }

    /// <summary>The program's <c>main</c>: the function of that name at the top of the entry
    /// module.</summary>
    private bool IsEntry(FunctionDecl fn) =>
        fn.Name == "main" && _comp.Entry is { } entry && ReferenceEquals(entry, _module)
        && _comp.AstOf(entry).Declarations.Contains(fn);

    private void InContext(Context context, Action walk)
    {
        var saved = _context;
        context.Outer = saved;
        _context = context;
        try
        {
            walk();
            // A mark to the right of an operator covers to the end of its expression, so only
            // now is it known that no site stood there. Coarser than the frame of a mark at the
            // start, on purpose: a 'try?' under such a mark that takes everything leaves it
            // unwarned — what it would need is the order of marks and frames by position, for
            // a warning about a line that carries two marks and says so already.
            foreach (var (mark, frame) in context.Rightward)
                if (!frame.Reached)
                    _de.Report("LYR-SEM0139", Severity.Warning, mark.KeywordSpan,
                        "nothing to the right of this 'try' throws — the mark says a call may fail where none can",
                        MarkOut(mark));
        }
        finally { _context = saved; }
    }

    // --- statements ---

    private void AnalyzeStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case Block b: foreach (var s in b.Statements) AnalyzeStmt(s); break;
            case TailExprStmt tail: AnalyzeExpr(tail.Expr); break;
            case BindingStmt bd:
                if (bd.Initializer is not null) AnalyzeExpr(bd.Initializer);
                // 'using let': the close it owes the scope, a site of the scope — where
                // the checker took it up: a binding that is no Closeable (SEM0143) owes nothing.
                if (bd.Cleanup is { Body: ExprStmt { Expr: TryExpr { Value: { } close } closing } } && !_types.TypeOf(close).IsError)
                {
                    _closing = closing;
                    AnalyzeStmt(bd.Cleanup);
                    _closing = null;
                }
                break;
            // A destructuring binding REQUIRES its initializer, and that initializer is a call like
            // any other: missing here, a throwing one escaped the walk entirely.
            case DestructuringStmt ds: AnalyzeExpr(ds.Initializer); break;
            case LetPatternStmt lp:
                AnalyzeExpr(lp.Initializer);
                if (lp.Else is not null) AnalyzeStmt(lp.Else);
                break;
            case ExprStmt es: AnalyzeExpr(es.Expr); break;
            case IfStmt f:
                AnalyzeExpr(f.Condition);
                AnalyzeStmt(f.Then);
                if (f.Else is not null) AnalyzeStmt(f.Else);
                break;
            case WhileStmt w: AnalyzeExpr(w.Condition); AnalyzeStmt(w.Body); break;
            case DoWhileStmt d: AnalyzeStmt(d.Body); AnalyzeExpr(d.Condition); break;
            case ForInStmt fo:
            {
                // A loop over the protocol makes two calls of its own,
                // 'iter()' once and 'next()' at every pass: throw sites at its head, which a 'try'
                // there marks — it covers the source and every pull.
                var walk = _types.ForInOf(fo);
                if (walk is not null && fo.Iterable is TryExpr { Kind: TryKind.Propagate, Catches.Length: 0 } head)
                {
                    // In a 'try' block the loop's calls are marked already: the head's mark
                    // says nothing new, and that is the one thing said about it.
                    var again = MarkedInTheProgram(head.KeywordSpan.Start);
                    if (again) MarksAgain(head);
                    var frame = Open(head.Catches, takesAll: false);
                    try
                    {
                        AnalyzeExpr(head.Value);
                        LoopCalls(walk, head.Value.Span);
                    }
                    finally { Close(); }
                    if (!frame.Reached && !again)
                        _de.Report("LYR-SEM0139", Severity.Warning, head.KeywordSpan,
                            "nothing this loop walks throws — the mark says a pull may fail where none can");
                }
                else
                {
                    // A refused head (LYR-SEM0163) is one error: its operand alone is asked.
                    AnalyzeExpr(TypeChecker.RefusedHead(fo) is { } refused ? refused.Value : fo.Iterable);
                    if (walk is not null) LoopCalls(walk, fo.Iterable.Span);
                }
                AnalyzeStmt(fo.Body);
                break;
            }
            case ReturnStmt r: if (r.Value is not null) AnalyzeExpr(r.Value); break;
            case BreakStmt { Value: { } broken }: AnalyzeExpr(broken); break;
            case YieldStmt y:
                if (y.Value is not null) AnalyzeExpr(y.Value);
                // A yield throws 'Cancelled' where close() finds its coroutine suspended.
                // One of a coroutine's body reaches the trys around it — a clause may catch it — and
                // the body covers what none takes. One outside a body (§10a) is a site like a
                // throw: covered by a clause around it or by its function's set.
                if (_cancelled is { } cancelled)
                {
                    if (_types.IsBodyYield(y)) Taken(cancelled);
                    else Site([cancelled], y.Span, "'yield'", needsMark: false);
                }
                break;
            case DeferStmt de: AnalyzeStmt(de.Body); break; // runs in the scope that registered it
            case ThrowStmt t:
                AnalyzeExpr(t.Value);
                Throw(t.Value, t.Span);
                break;
            case TryStmt tr:
            {
                // The block form marks its whole body (the block form of the same thing);
                // a clause is not covered by its own try, only by those around it.
                var frame = Open(tr.Catches, takesAll: false, expanded: Synthesized(tr.Span));
                try { AnalyzeStmt(tr.Body); }
                finally { Close(); }
                if (!frame.Reached)
                    _de.Report("LYR-SEM0139", Severity.Warning, KeywordOf(tr.Span),
                        "nothing in this 'try' block throws — its 'catch' clauses never run");
                foreach (var c in tr.Catches) AnalyzeStmt(c.Body);
                break;
            }
            case MatchStmt m:
                AnalyzeExpr(m.Scrutinee);
                foreach (var arm in m.Arms) AnalyzeArm(arm);
                break;
        }
    }

    private void AnalyzeArm(MatchArm arm)
    {
        if (arm.Guard is not null) AnalyzeExpr(arm.Guard);
        if (arm.Body is Block b) AnalyzeStmt(b);
        else if (arm.Body is Expr e) AnalyzeExpr(e);
    }

    // --- expressions: calls, pulls and desugared operators are the sites that need a mark ---

    private void AnalyzeExpr(Expr expr)
    {
        if (_types.IsRefused(expr)) Unknown(expr.Span.Start);
        switch (expr)
        {
            case CallExpr call:
                AnalyzeCallee(call.Callee);
                foreach (var a in call.Arguments) AnalyzeExpr(a);
                if (ClauseLostATypeOf(call.Callee)) Unknown(call.Span.Start);

                // A pull — 'c.next()' — is the throw site of a coroutine, never the call that
                // built it (#73); the checker marked it, knowing the receiver's type.
                if (_types.ThrownByPull(call.Callee) is { } pulled)
                    Site(pulled, call.Span, "'next()'");
                else
                {
                    // 'Walker.walk(d)' stands for the member call it was checked as.
                    var thrown = _types.CallThrows(call);
                    var callee = call.Callee;
                    if (thrown.Length == 0 && _types.OperatorCallOf(call) is { } meant)
                    {
                        thrown = _types.CallThrows(meant);
                        callee = meant.Callee;
                    }
                    Site(thrown, call.Span, $"the call to '{CalleeName(call.Callee)}'", calleeThrowsAt: CalleeThrowsSpan(callee), isCall: true);
                }
                break;
            case IdentifierExpr or MemberExpr:
                if (expr is MemberExpr m) AnalyzeExpr(m.Target);
                break;
            case LambdaExpr lam:
                // Its own context: the body runs later, outside every try around it, and throws what
                // the lambda's type says — a generator lambda's, what its coroutine's
                // pulls throw.
                InContext(new Context(LambdaThrows(lam), "the lambda", canDeclare: false) { Body = lam.Body }, () =>
                {
                    if (lam.Body is Block b) AnalyzeStmt(b);
                    else if (lam.Body is Expr e) AnalyzeExpr(e);
                });
                break;
            // A plain mark over what is marked already — under a 'try' block, under another
            // mark, behind one that stands to its left in the same expression: it says nothing
            // the other does not. Not the close a 'using let' writes for itself.
            case TryExpr { Kind: TryKind.Propagate, Catches.Length: 0 } again
                when MarkedInTheProgram(again.KeywordSpan.Start) && !ReferenceEquals(again, _closing):
                MarksAgain(again);
                AnalyzeExpr(again.Value);
                break;
            // A mark to the right of an operator: it covers from where it stands to the end
            // of the expression it stands in — its operand, and what the walk meets behind it.
            case TryExpr { Reach: not null } rightward:
                _context.Rightward.Add((rightward, new Frame([], takesAll: false) { Expanded = Synthesized(rightward.KeywordSpan) }));
                AnalyzeExpr(rightward.Value);
                break;
            case TryExpr tried:
            {
                // 'try?' and 'try!' take every error themselves; the expression form's clauses take
                // what they cover and are not inside their own try, as the block's are not.
                var frame = Open(tried.Catches, takesAll: tried.Kind != TryKind.Propagate, expanded: Synthesized(tried.KeywordSpan));
                try { AnalyzeExpr(tried.Value); }
                finally { Close(); }
                if (!frame.Reached && !ReferenceEquals(tried, _closing))
                    _de.Report("LYR-SEM0139", Severity.Warning, tried.KeywordSpan, tried.Catches.Length > 0
                        ? "nothing under this 'try' throws — its 'catch' clauses never run"
                        : $"nothing under this '{Spelled(tried.Kind)}' throws — the mark says a call may fail where none can",
                        MarkOut(tried));
                foreach (var c in tried.Catches) AnalyzeStmt(c.Body);
                break;
            }
            case UnaryExpr u: AnalyzeExpr(u.Operand); Operator(u); break;
            case ComptimeExpr ct: AnalyzeExpr(ct.Inner); break;
            case ThrowExpr te:
                AnalyzeExpr(te.Value);
                Throw(te.Value, te.Span);
                break;
            case PostfixExpr p: AnalyzeExpr(p.Operand); break;
            case BinaryExpr b: AnalyzeExpr(b.Left); AnalyzeExpr(b.Right); Operator(b); break;
            case AssignExpr a: AnalyzeExpr(a.Target); AnalyzeExpr(a.Value); Operator(a); break;
            case RangeExpr r: AnalyzeExpr(r.Low); AnalyzeExpr(r.High); break;
            case SliceRangeExpr sr: if (sr.Low is not null) AnalyzeExpr(sr.Low); if (sr.High is not null) AnalyzeExpr(sr.High); break;
            case CastExpr c: AnalyzeExpr(c.Operand); break;
            case TypeTestExpr tt: AnalyzeExpr(tt.Operand); break;
            case IndexExpr ix: AnalyzeExpr(ix.Target); AnalyzeExpr(ix.Index); Operator(ix); break;
            case FieldByInfoExpr byInfo: AnalyzeExpr(byInfo.Target); AnalyzeExpr(byInfo.Info); break;
            case PayloadByInfoExpr pb: AnalyzeExpr(pb.Target); AnalyzeExpr(pb.Variant); AnalyzeExpr(pb.Field); break;
            case ComptimeIfExpr cif: AnalyzeExpr(cif.Condition); AnalyzeExpr(cif.Then); AnalyzeExpr(cif.Else); break;
            case VariantInitExpr vi:
                AnalyzeExpr(vi.Target); AnalyzeExpr(vi.Variant);
                foreach (var f in vi.Fields) AnalyzeExpr(f.Value);
                foreach (var r in vi.Rounds) AnalyzeExpr(r.Item.Value);
                break;
            case ArrayLitExpr arr: foreach (var e in arr.Elements) AnalyzeExpr(e); break;
            case TupleLitExpr tu: foreach (var e in tu.Elements) AnalyzeExpr(e); break;
            case StructInitExpr si:
                foreach (var f in si.Fields) AnalyzeExpr(f.Value);
                foreach (var r in si.Rounds) AnalyzeExpr(r.Item.Value);
                break;
            case WithExpr w: AnalyzeExpr(w.Target); foreach (var f in w.Fields) AnalyzeExpr(f.Value); break;
            case InterpolatedStringExpr fs:
                foreach (var seg in fs.Segments) if (seg is InterpHole h) AnalyzeExpr(h.Expr);
                break;
            case LetCondExpr lc: AnalyzeExpr(lc.Initializer); break;
            case IfExpr iff:
                AnalyzeExpr(iff.Condition); AnalyzeExpr(iff.Then); AnalyzeExpr(iff.Else);
                break;
            case BlockExpr block: AnalyzeStmt(block.Block); break;
            case LoopExpr loop: AnalyzeStmt(loop.Body); break;
            case MatchExpr ma:
                AnalyzeExpr(ma.Scrutinee);
                foreach (var arm in ma.Arms) AnalyzeArm(arm);
                break;
        }
    }

    private LyrType[] LambdaThrows(LambdaExpr lam) => _types.TypeOf(lam) switch
    {
        FnType { Return: CoroutineOf made } when _types.IsGeneratorLambda(lam) =>
            BodyCovers(made.Throws, coroutine: true),
        FnType { Throws: var lambdaSet } => lambdaSet,
        _ => [],
    };

    /// <summary>What a function's body covers: its set — and in a coroutine's body the
    /// <c>Cancelled</c> close() throws at its yields, which the runner takes, so a call of a
    /// helper that yields and passes it on (§10a) is covered as the body's own yields are.</summary>
    private LyrType[] BodyCovers(LyrType[] declared, bool coroutine) =>
        coroutine && _cancelled is { } cancelled ? [.. declared, cancelled] : declared;

    // Callee position: the function reference itself is legitimate; only its sub-expressions run.
    private void AnalyzeCallee(Expr callee)
    {
        if (callee is MemberExpr m) AnalyzeExpr(m.Target);
        else if (callee is not IdentifierExpr) AnalyzeExpr(callee);
    }

    /// <summary>An operator that IS a call — <c>a + b</c> through <c>Add</c>, <c>x[k]</c> through
    /// an index interface — throws what its method throws, and is marked like one.</summary>
    /// <remarks>No operator's method throws in 5.0: the interfaces of <c>std.core</c> declare no
    /// set, and a method may not throw more than its interface's (LYR-SEM0042). Should one ever,
    /// its site is asked here where its NODE begins — and a mark that covers by position
    /// (<see cref="TryReach"/>) would need where its sign stands: in <c>a + try b + c</c> the
    /// second <c>+</c> stands behind the mark, and its node begins at <c>a</c>.</remarks>
    private void Operator(Expr node)
    {
        if (_types.OperatorCallOf(node) is { } call && _types.CallThrows(call) is { Length: > 0 } thrown)
            Site(thrown, node.Span, $"the operator's '{CalleeName(call.Callee)}'", calleeThrowsAt: CalleeThrowsSpan(call.Callee));
    }

    // --- sites ---

    private void Throw(Expr value, Span span)
    {
        // A binding that carries a set throws exactly the set (a precise rethrow): what reached
        // its clause, not the 'Error' it is typed as.
        if (value is IdentifierExpr id && _types.RefOf(id) is LocalSymbol { Declaration: CatchClause clause }
            && _types.CatchSet(clause) is { } set)
        {
            Site(set, span, "'throw'", needsMark: false);
            return;
        }
        // So does a type-set pattern's binding of several types: what it may hold is the set.
        if (value is IdentifierExpr held && _types.RefOf(held) is LocalSymbol { Declaration: TypeSetPattern { Types.Length: > 1 } pattern, IsMutable: false }
            && _types.TypeSet(pattern) is { } tested)
        {
            Site(tested, span, "'throw'", needsMark: false);
            return;
        }
        var thrown = _types.TypeOf(value);
        if (thrown is null || thrown.IsError) return;
        // What is no Error was refused where it is thrown (SEM0030); covering it is no question.
        if (_root is not null && !_covers(thrown, _root, _module)) return;
        Site([thrown], span, "'throw'", needsMark: false);
    }

    /// <summary>The two calls a loop over the protocol makes, sites at its head.</summary>
    private void LoopCalls(TypeResult.ForInProtocol walk, Span head)
    {
        Site(_types.CallThrows(walk.IterCall), head, "the loop's 'iter()'", calleeThrowsAt: CalleeThrowsSpan(walk.IterCall.Callee));
        // A coroutine's pull throws what its body throws, which the checker noted (#73).
        var pulled = _types.ThrownByPull(walk.NextCall.Callee);
        Site(pulled ?? _types.CallThrows(walk.NextCall), head, "the loop's 'next()'", calleeThrowsAt: CalleeThrowsSpan(walk.NextCall.Callee));
        if (walk.Close is { Body: ExprStmt { Expr: CallExpr close } })
            Site(_types.CallThrows(close), head, "the loop's 'close()'", calleeThrowsAt: CalleeThrowsSpan(close.Callee));
    }

    private Span? CalleeThrowsSpan(Expr callee)
    {
        var target = _types.RefOf(callee);
        if (target is ImportBindingSymbol binding) target = binding.Target;
        if (target is not FunctionSymbol { Declaration: FunctionDecl fn }) return null;
        if (fn.Throws?.Span is { File.IsValid: true } ts) return ts;
        return fn.NameSpan.File.IsValid ? fn.NameSpan : null;
    }

    /// <summary>A throw site: marked — unless it is a <c>throw</c>, which is its own mark — and every
    /// type it may throw covered by a clause around it or by the context's set.</summary>
    private void Site(LyrType[] thrown, Span at, string what, bool needsMark = true, Span? calleeThrowsAt = null, bool isCall = false)
    {
        if (thrown.Length == 0) return;
        var position = at.Start;
        if (thrown.Any(t => t.IsError))
        {
            Unknown(position);
            return;
        }
        foreach (var (mark, frame) in _context.Rightward)
            if (Covers(mark, position)) frame.Reached = true;
        var calleeLabel = calleeThrowsAt is { File.IsValid: true } ct && ct != at
            ? new[] { new LabeledSpan(ct, "callee throws here") }
            : null;
        if (needsMark && !Marked(position))
        {
            // A mark further right in the same expression covers what stands behind it, not this.
            if (MarkBehind(_context.Body, position) is { } behind)
                _de.Report(new Diagnostic("LYR-SEM0138", Severity.Error, at,
                    $"{what} throws {SetText(thrown)} and stands left of the 'try' that marks the rest of the expression — "
                    + "a mark covers what is to its right",
                    [new DiagnosticNote(behind.KeywordSpan, "at the start of the expression it covers all of it: 'try a() + b()'")])
                {
                    Labels = calleeLabel,
                });
            else
                _de.Report(new Diagnostic("LYR-SEM0138", Severity.Error, at,
                    $"{what} throws {SetText(thrown)} — mark it 'try', so the propagation is seen where it happens",
                    isCall ? Marks(thrown, at) : [])
                {
                    Labels = calleeLabel,
                });
            return;
        }
        var ownerLabels = _context.Owner is { } owner
            ? (owner.Throws?.Span is { File.IsValid: true } ots
                ? new[] { new LabeledSpan(ots, "enclosing 'throws' clause here") }
                : owner.NameSpan.File.IsValid
                    ? new[] { new LabeledSpan(owner.NameSpan, $"enclosing function '{owner.Name}' declared here") }
                    : null)
            : null;
        foreach (var t in thrown)
        {
            if (Taken(t) || _context.Declared.Any(d => _covers(t, d, _module))) continue;
            // 'main' covers 'Cancelled' itself: nobody above it can answer a
            // cancellation, so the clause said nothing. It is noted — 'main' throws it from here
            // on as though it were written, and an error that leaves 'main' is reported.
            if (_context.Entry is { } main && _cancelled is { } cancelled && LyrType.Equal(t, cancelled))
            {
                _types.RecordEntryThrows(main, cancelled);
                continue;
            }
            _de.Report(new Diagnostic("LYR-SEM0034", Severity.Error, at, _context.CanDeclare
                ? $"{what} throws '{TypeFacts.Display(t)}', which no 'catch' here and no 'throws' of "
                  + $"{_context.Name} covers — catch it, or add it to the 'throws'"
                : _context.Name == "the lambda"
                    ? $"{what} throws '{TypeFacts.Display(t)}', which no 'catch' in the lambda covers and its type "
                      + (_context.Declared.Length == 0 ? "does not throw" : $"throws only {SetText(_context.Declared)}")
                      + " — catch it inside, or give the lambda a type that throws it"
                    : $"{what} throws '{TypeFacts.Display(t)}', and {_context.Name} cannot throw — catch it there")
            {
                Labels = ownerLabels,
            });
        }
    }

    /// <summary>
    /// The marks that would answer an unmarked call. <c>try</c> only where the function's own set
    /// covers every error the call throws — else the mark moves the error to the clause, which is
    /// another finding. <c>try?</c> takes every error and gives the call's value as an optional, so it
    /// is offered where the call is the whole of its expression: it covers everything to its right,
    /// and a sum or a member access after the call would be marked with it. Both change how the
    /// program treats an error, so a reader decides.
    /// </summary>
    private DiagnosticNote[] Marks(LyrType[] thrown, Span call)
    {
        if (!call.File.IsValid || Synthesized(call) || _comp.Unwatched(_module) || _comp.IsNative(_module)) return [];
        var notes = new List<DiagnosticNote>();
        var here = new Span(call.File, call.Start, call.Start);
        var covered = thrown.All(t => _context.Declared.Any(d => _covers(t, d, _module))
            || (_context.Entry is not null && _cancelled is { } c && LyrType.Equal(t, c)));
        if (covered)
            notes.Add(DiagnosticNote.Suggest("mark the call 'try'", new Replacement(here, "try ", Applicability.NeedsReview)));
        if (StandsAlone(_comp.Sources.GetText(call.File), call))
            notes.Add(DiagnosticNote.Suggest("mark the call 'try?': an error gives null",
                new Replacement(here, "try? ", Applicability.NeedsReview)));
        return [.. notes];
    }

    /// <summary>Whether the text before the call starts an expression and the text after it ends one:
    /// a name, a bracket or a separator on either side, not an operator.</summary>
    private static bool StandsAlone(string text, Span call)
    {
        var before = call.Start - 1;
        while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
        var starts = before < 0 || text[before] switch
        {
            '(' or ',' or '{' or ';' or '}' or '[' => true,
            '=' => before == 0 || text[before - 1] is not ('=' or '!' or '<' or '>'),
            _ => text[..(before + 1)].EndsWith("return", StringComparison.Ordinal)
                && (before < 6 || !(char.IsLetterOrDigit(text[before - 6]) || text[before - 6] == '_')),
        };
        var after = call.End;
        while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
        var ends = after >= text.Length || text[after] is ';' or ',' or ')' or '}' or ']';
        return starts && ends;
    }

    /// <summary>Does the called function's clause name a type that did not resolve? The set it
    /// keeps leaves such a type out, so the call looks as if it threw less than it was written to.</summary>
    private bool ClauseLostATypeOf(Expr callee)
    {
        var target = _types.RefOf(callee);
        if (target is ImportBindingSymbol binding) target = binding.Target;
        return target is FunctionSymbol { Declaration: FunctionDecl { Throws.Types: var named } fn }
            && named.Length > _types.DeclaredThrows(fn).Length;
    }

    /// <summary>What stands at <paramref name="position"/> was refused, so what it throws is not
    /// known: every <c>try</c> over it may be reached. Through the contexts around this one too — a
    /// lambda's body can decide what the call it is handed to throws. Nothing is covered or kept:
    /// no type is known to cover. Only once an error is out: a compile-time body or a macro's
    /// argument carries the error type in a program that is fine, and such a program keeps its warnings.</summary>
    private void Unknown(int position)
    {
        if (!_de.HasErrors) return;
        for (var context = _context; context is not null; context = context.Outer)
        {
            foreach (var frame in context.Frames) frame.Reached = true;
            foreach (var (mark, frame) in context.Rightward)
                if (Covers(mark, position)) frame.Reached = true;
        }
    }

    /// <summary>
    /// Does an enclosing <c>try</c> take it — a <c>try?</c> or <c>try!</c>, a catch-all, or a clause
    /// whose type covers it? The error reaches the open <c>try</c>s from the innermost out, up to
    /// and including the one that takes it, and no further.
    /// </summary>
    private bool Taken(LyrType thrown)
    {
        for (var i = _context.Frames.Count - 1; i >= 0; i--)
        {
            var frame = _context.Frames[i];
            frame.Reached = true;
            if (frame.Kept is { } kept && !kept.Any(t => LyrType.Equal(t, thrown))) kept.Add(thrown);
            if (frame.TakesAll) return true;
            foreach (var clause in frame.Catches)
            {
                if (clause.TakesAll) return true;
                if (clause.BindingTypes.Length > 0)
                {
                    if (_types.CatchSet(clause) is not { } set || set.Any(s => _covers(thrown, s, _module))) return true;
                    continue;
                }
                if (_types.CatchType(clause) is not { } caught || _covers(thrown, caught, _module)) return true;
            }
        }
        return false;
    }

    /// <summary>Is a throw site at <paramref name="position"/> marked: under an open <c>try</c>
    /// of this context, or behind a mark that stands to its left in the same expression?</summary>
    private bool Marked(int position) =>
        _context.Frames.Count > 0 || _context.Rightward.Any(r => Covers(r.Mark, position));

    /// <summary><see cref="Marked"/>, counting only what the program wrote: under a macro's own
    /// <c>try</c>, a mark the caller wrote is the one the caller needs — the body of
    /// <c>retry!(3) { result = try fetch(); }</c> is marked as it would be without the macro, and
    /// taking the mark out would make the caller's code depend on how the macro is written.</summary>
    /// <summary>Whether a span lies in a synthesized file: a macro's own result, written as source and
    /// read back, rather than what the program wrote.</summary>
    private bool Synthesized(Span span) => span != default && _comp.Sources.OriginOf(span.File) is not null;

    private bool MarkedInTheProgram(int position) =>
        _context.Frames.Any(f => !f.Expanded) || _context.Rightward.Any(r => !r.Frame.Expanded && Covers(r.Mark, position));

    private static bool Covers(TryExpr mark, int position) =>
        mark.Reach is { } reach && position >= mark.KeywordSpan.Start && position < reach.End;

    private void MarksAgain(TryExpr again) =>
        _de.Report("LYR-SEM0139", Severity.Warning, again.KeywordSpan,
            "this 'try' marks what a 'try' around it or to its left marks already — one mark covers the expression",
            MarkOut(again));

    /// <summary>The mark taken out, where it is a plain <c>try</c> without clauses: <c>try?</c> and
    /// <c>try!</c> change the value's type, and a clause is code.</summary>
    private DiagnosticNote[] MarkOut(TryExpr mark) =>
        mark is { Kind: TryKind.Propagate, Catches.Length: 0 }
            ? [DiagnosticNote.Suggest("take the 'try' out", SourceEdits.DeleteWord(_comp.Sources, mark.KeywordSpan))]
            : [];

    /// <summary>The mark to the right of an operator that stands BEHIND <paramref name="position"/>
    /// in the same expression — what an unmarked site left of it is told about. Not one in a
    /// lambda: its body is a context of its own.</summary>
    private static TryExpr? MarkBehind(Node? body, int position)
    {
        if (body is null) return null;
        TryExpr? found = null;
        Walk(body);
        return found;

        void Walk(Node node)
        {
            if (found is not null) return;
            if (node is TryExpr { Reach: { } reach } mark && reach.From <= position && position < mark.KeywordSpan.Start)
            {
                found = mark;
                return;
            }
            foreach (var child in AstChildren.Of(node))
                if (child is not LambdaExpr) Walk(child);
        }
    }

    private static string Spelled(TryKind kind) =>
        kind switch { TryKind.Optional => "try?", TryKind.Force => "try!", _ => "try" };

    private Frame Open(CatchClause[] catches, bool takesAll, bool expanded = false)
    {
        var frame = new Frame(catches, takesAll) { Expanded = expanded };
        _context.Frames.Add(frame);
        return frame;
    }

    private void Close() => _context.Frames.RemoveAt(_context.Frames.Count - 1);

    private static Span KeywordOf(Span statement) =>
        new(statement.File, statement.Start, Math.Min(statement.End, statement.Start + "try".Length));

    private static string SetText(LyrType[] set) =>
        set.Length == 1 ? $"'{TypeFacts.Display(set[0])}'" : $"[{string.Join(", ", set.Select(TypeFacts.Display))}]";

    private static string CalleeName(Expr callee) => callee switch
    {
        IdentifierExpr id => id.Name,
        MemberExpr m => m.Member,
        _ => "function"
    };
}
