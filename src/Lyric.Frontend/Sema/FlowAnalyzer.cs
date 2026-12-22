using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>
/// Definite-assignment analysis: a local or parameter must be assigned before every read.
/// A structured data-flow analysis over the AST — the "assigned" set is threaded through the
/// statements; at an if-else it is the intersection of both branches, and loops are treated
/// conservatively. Runs after type checking and uses its symbol bindings
/// (<see cref="TypeResult"/>).
/// </summary>
internal sealed class FlowAnalyzer
{
    private readonly Compilation _comp;
    private readonly TypeResult _types;
    private readonly DiagnosticEngine _de;

    private readonly IReadOnlySet<ModuleSymbol>? _scope;

    public FlowAnalyzer(Compilation comp, TypeResult types, DiagnosticEngine de, IReadOnlySet<ModuleSymbol>? scope = null)
    {
        _scope = scope;
        _comp = comp;
        _types = types;
        _de = de;
    }

    /// <summary>A loop around the statement being analyzed: its label, the sets its
    /// breaks carried out of it, and those its continues carried to its next pass.</summary>
    private sealed class LoopFrame(string? label)
    {
        public string? Label => label;
        public List<HashSet<Symbol>> Exits { get; } = new();
        public List<HashSet<Symbol>> Continues { get; } = new();
    }

    /// <summary>The loops around the statement being analyzed, innermost last; a lambda's body
    /// starts with none.</summary>
    private List<LoopFrame> _loopFrames = new();

    private HashSet<Symbol> InFrame(LoopFrame frame, Func<HashSet<Symbol>> body)
    {
        _loopFrames.Add(frame);
        try { return body(); }
        finally { _loopFrames.RemoveAt(_loopFrames.Count - 1); }
    }

    /// <summary>The loop a 'break' leaves: the one its label names, or the innermost.</summary>
    private LoopFrame? TargetFrame(string? label)
    {
        for (var i = _loopFrames.Count - 1; i >= 0; i--)
            if (label is null || _loopFrames[i].Label == label) return _loopFrames[i];
        return null;
    }

    public void Run()
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module) || _scope is not null && !_scope.Contains(module)) continue;
            _types.Writing = module; // what is said of the module's functions is the module's
            foreach (var decl in _comp.AstOf(module).Declarations)
                AnalyzeDecl(decl);
        }
        _types.Writing = null;
    }

    private void AnalyzeDecl(Decl decl)
    {
        switch (decl)
        {
            case GlobalBindingDecl g:
                if (g.Binding.Initializer is { } gInit) AnalyzeExpr(gInit, NewSet());
                break;
            case FunctionDecl fn: AnalyzeFunction(fn); break;
            case StructDecl s:
                foreach (var m in s.Members) AnalyzeMember(m);
                break;
            case ClassDecl c:
                foreach (var m in c.Members) AnalyzeMember(m);
                break;
            case EnumDecl e:
                foreach (var v in e.Variants)
                    foreach (var sf in v.StructFields ?? [])
                        if (sf.Default is { } vDef) AnalyzeExpr(vDef, NewSet());
                foreach (var sb in e.Statics)
                    if (sb.Binding.Initializer is { } sbInit) AnalyzeExpr(sbInit, NewSet());
                foreach (var f in e.Methods) AnalyzeFunction(f);
                break;
            case InterfaceDecl i:
                foreach (var sb in i.Statics)
                    if (sb.Binding.Initializer is { } sbInit) AnalyzeExpr(sbInit, NewSet());
                foreach (var f in i.Members) AnalyzeFunction(f);
                break;
            case ExtendDecl x:
                foreach (var sb in x.Statics)
                    if (sb.Binding.Initializer is { } sbInit) AnalyzeExpr(sbInit, NewSet());
                foreach (var f in x.Methods) AnalyzeFunction(f);
                break;
        }
    }

    private void AnalyzeMember(Decl member)
    {
        switch (member)
        {
            case FunctionDecl f: AnalyzeFunction(f); break;
            case FieldDecl fd when fd.Default is { } def: AnalyzeExpr(def, NewSet()); break;
            case StaticBindingDecl sb when sb.Binding.Initializer is { } init: AnalyzeExpr(init, NewSet()); break;
        }
    }

    private void AnalyzeFunction(FunctionDecl fn)
    {
        var assigned = NewSet();
        foreach (var p in fn.Parameters)
        {
            if (p.Default is not null) AnalyzeExpr(p.Default, Clone(assigned));
            if (_types.RefOf(p) is { } ps) assigned.Add(ps); // parameters are assigned
        }
        if (fn.Body is null) return;
        AnalyzeStatements(fn.Body.Statements, assigned);
    }

    // Returns the assigned set AFTER the statements, sequentially.
    /// <summary>Every name binding in a pattern, nested tuples included. <c>_</c> binds nothing and
    /// therefore does not appear.</summary>
    private static IEnumerable<Pattern> BoundNames(Pattern pattern)
    {
        switch (pattern)
        {
            case BindingPattern: yield return pattern; break;
            case TypePattern { Name: not null }: yield return pattern; break;
            case TypeSetPattern { Name: not null }: yield return pattern; break;
            case TuplePattern t:
                foreach (var element in t.Elements)
                    foreach (var inner in BoundNames(element)) yield return inner;
                break;
        }
    }

    private HashSet<Symbol> AnalyzeStatements(IEnumerable<Stmt> stmts, HashSet<Symbol> assigned)
    {
        foreach (var s in stmts) assigned = AnalyzeStmt(s, assigned);
        return assigned;
    }

    private HashSet<Symbol> AnalyzeStmt(Stmt stmt, HashSet<Symbol> assigned)
    {
        switch (stmt)
        {
            case Block b:
                return AnalyzeStatements(b.Statements, assigned);
            case BindingStmt bd:
                // a local 'fn' is assigned within its own lambda: the body runs once called,
                // and the binding holds the closure by then
                if (bd.LocalFunction && _types.RefOf(bd) is { } own) assigned.Add(own);
                if (bd.Initializer is not null)
                {
                    AnalyzeExpr(bd.Initializer, assigned);
                    if (_types.RefOf(bd) is { } sym) assigned.Add(sym);
                }
                return assigned; // without an initializer: declared, but unassigned

            // 'let (a, b) = …' — the initializer is required, so ALL bound names are assigned
            // afterwards. Without this case the analysis holds them empty and reports LYR-SEM0018
            // on the first use.
            case DestructuringStmt d:
                AnalyzeExpr(d.Initializer, assigned);
                AddPatternBindings(d.Pattern, assigned);
                return assigned;

            // 'let P = e else { … };' — the else block leaves (the checker proved it), so after
            // the statement every name the pattern binds is assigned.
            case LetPatternStmt lp:
                AnalyzeExpr(lp.Initializer, assigned);
                if (lp.Else is not null) AnalyzeStatements(lp.Else.Statements, Clone(assigned));
                AddPatternBindings(lp.Pattern, assigned);
                return assigned;
            case ExprStmt es:
                AnalyzeExpr(es.Expr, assigned);
                return assigned;
            case TailExprStmt tail:
                AnalyzeExpr(tail.Expr, assigned);
                return assigned;
            case ReturnStmt r:
                if (r.Value is not null) AnalyzeExpr(r.Value, assigned);
                return assigned;
            case ThrowStmt t:
                AnalyzeExpr(t.Value, assigned);
                return assigned;
            case YieldStmt y:
                if (y.Value is not null) AnalyzeExpr(y.Value, assigned);
                return assigned;
            case DeferStmt de:
                return AnalyzeStmt(de.Body, assigned);
            case IfStmt f:
                return AnalyzeIf(f, assigned);
            case WhileStmt w:
                AnalyzeExpr(w.Condition, assigned);
                InFrame(new LoopFrame(w.Label), () => AnalyzeStatements(w.Body.Statements, Clone(assigned))); // the body may not run
                return assigned;
            case DoWhileStmt d:
            {
                // The body runs at least once. The condition is reached from the body's end and from
                // every 'continue'; the loop is left where it is false and by every 'break' (07 §1.5).
                var frame = new LoopFrame(d.Label);
                var end = InFrame(frame, () => AnalyzeStatements(d.Body.Statements, Clone(assigned)));
                var atCondition = frame.Continues.Aggregate(end, Intersect);
                AnalyzeExpr(d.Condition, atCondition);
                return frame.Exits.Aggregate(atCondition, Intersect);
            }
            case ForInStmt fo:
                AnalyzeExpr(fo.Iterable, assigned);
                var loopSet = Clone(assigned);
                if (_types.RefOf(fo) is { } lv) loopSet.Add(lv);
                if (fo.Pattern is not null) AddPatternBindings(fo.Pattern, loopSet);
                InFrame(new LoopFrame(fo.Label), () => AnalyzeStatements(fo.Body.Statements, loopSet));
                return assigned;
            // What a break carries out of its loop: the set as it stands here — after a
            // 'loop', what every one of its breaks saw.
            case BreakStmt br:
                if (br.Value is not null) AnalyzeExpr(br.Value, assigned);
                TargetFrame(br.Label)?.Exits.Add(Clone(assigned));
                return assigned;
            case ContinueStmt co:
                TargetFrame(co.Label)?.Continues.Add(Clone(assigned));
                return assigned;
            case TryStmt tr:
            {
                var afterBody = AnalyzeStatements(tr.Body.Statements, Clone(assigned));
                var everyCatchLeaves = true;
                foreach (var c in tr.Catches)
                {
                    var catchSet = Clone(assigned);
                    if (_types.RefOf(c) is { } bind) catchSet.Add(bind); // the catch assigns the binding
                    AnalyzeStatements(c.Body.Statements, catchSet);
                    if (!Flow.AlwaysExits(c.Body, _types)) everyCatchLeaves = false;
                }
                // The body may have thrown mid-way, so what it assigns counts afterwards only
                // when the throw cannot lead past the try: every catch leaves. Then the one way
                // to the statement after it is the body's own end (§7.7).
                return everyCatchLeaves ? afterBody : assigned;
            }
            case MatchStmt m:
            {
                AnalyzeExpr(m.Scrutinee, assigned);
                HashSet<Symbol>? merged = null; // intersection of the arm assignments, non-leaving arms only
                foreach (var arm in m.Arms)
                {
                    var armSet = Clone(assigned);
                    AddPatternBindings(arm.Pattern, armSet);
                    if (arm.Guard is not null) AnalyzeExpr(arm.Guard, armSet);
                    var exits = false;
                    if (arm.Body is Block ab)
                    {
                        armSet = AnalyzeStatements(ab.Statements, armSet);
                        exits = Flow.AlwaysExits(ab, _types);
                    }
                    else if (arm.Body is Expr ae)
                    {
                        AnalyzeExpr(ae, armSet);
                        exits = _types.TypeOf(ae) is NeverType; // '_ => panic("…")' completes no more than a block that throws
                    }
                    if (!exits) merged = merged is null ? armSet : Intersect(merged, armSet);
                }
                // An exhaustive match runs exactly one arm, so whatever ALL continuing arms assign
                // is definitely assigned afterwards. merged == null means every arm leaves.
                if (_types.IsMatchExhaustive(m) && m.Arms.Length > 0)
                    return merged ?? assigned;
                return assigned;
            }
            default: // error
                return assigned;
        }
    }

    private HashSet<Symbol> AnalyzeIf(IfStmt f, HashSet<Symbol> assigned)
    {
        HashSet<Symbol> thenStart;
        if (f.Condition is LetCondExpr lc)
        {
            AnalyzeExpr(lc.Initializer, assigned);
            thenStart = Clone(assigned);
            AddPatternBindings(lc.Pattern, thenStart);
        }
        else
        {
            AnalyzeExpr(f.Condition, assigned);
            thenStart = Clone(assigned);
        }
        // A branch that does not complete — it returns, throws, jumps or gives 'never' — adds
        // nothing to what follows: its jump carried its set where it went (07 §1.5).
        var thenSet = AnalyzeStatements(f.Then.Statements, thenStart);
        var thenExits = Flow.AlwaysExits(f.Then, _types);

        if (f.Else is null)
            return assigned; // without an else nothing is definitely new; the then branch may be skipped

        var elseSet = AnalyzeStmt(f.Else, Clone(assigned));
        var elseExits = Flow.AlwaysExits(f.Else, _types);

        if (thenExits && elseExits) return assigned;          // unreachable afterwards
        if (thenExits) return elseSet;                        // the continuation follows else
        if (elseExits) return thenSet;                        // the continuation follows then
        return Intersect(thenSet, elseSet);                   // only what BOTH branches assign
    }

    // Checks reads, where unassigned is an error, and handles assignments.
    /// <summary>A 'comptime for' item of an initializer: its variable is the round's,
    /// assigned as a loop's is; the value is read once, as the body of a loop is.</summary>
    private void AnalyzeInitRound(StructInitRound round, HashSet<Symbol> assigned)
    {
        AnalyzeExpr(round.Iterable, assigned);
        var roundSet = Clone(assigned);
        if (_types.RefOf(round) is { } variable) roundSet.Add(variable);
        AnalyzeExpr(round.Item.Value, roundSet);
    }

    private void AnalyzeExpr(Expr expr, HashSet<Symbol> assigned)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                if (_types.RefOf(id) is LocalSymbol or ParameterSymbol && _types.RefOf(id) is { } s && !assigned.Contains(s))
                {
                    _de.Report("LYR-SEM0018", Severity.Error, id.Span, $"use of possibly unassigned variable '{id.Name}'");
                    assigned.Add(s); // suppress follow-up errors
                }
                return;
            case AssignExpr a:
                AnalyzeExpr(a.Value, assigned);
                if (a.Target is IdentifierExpr tid && _types.RefOf(tid) is LocalSymbol or ParameterSymbol && _types.RefOf(tid) is { } ts)
                {
                    if (a.Operator is not null && !assigned.Contains(ts)) // a compound assignment reads first
                        _de.Report("LYR-SEM0018", Severity.Error, tid.Span, $"use of possibly unassigned variable '{tid.Name}'");
                    assigned.Add(ts);
                }
                else AnalyzeExpr(a.Target, assigned); // field or index target: the sub-expressions are reads
                return;
            case BinaryExpr b: AnalyzeExpr(b.Left, assigned); AnalyzeExpr(b.Right, assigned); return;
            case UnaryExpr u: AnalyzeExpr(u.Operand, assigned); return;
            case ComptimeExpr ct: AnalyzeExpr(ct.Inner, assigned); return;
            case ThrowExpr te: AnalyzeExpr(te.Value, assigned); return;
            // 'try?' may fail anywhere in its operand and go on with null: what the operand assigns
            // is definite only inside it.
            case TryExpr { Kind: TryKind.Optional } tr: AnalyzeExpr(tr.Value, Clone(assigned)); return;
            // The expression form, as the block form: the operand may have failed mid-way, so what it
            // assigns counts afterwards only when every clause leaves (§7.7).
            case TryExpr { Catches.Length: > 0 } tr:
            {
                var afterValue = Clone(assigned);
                AnalyzeExpr(tr.Value, afterValue);
                var everyClauseLeaves = true;
                foreach (var c in tr.Catches)
                {
                    var clauseSet = Clone(assigned);
                    if (_types.RefOf(c) is { } bind) clauseSet.Add(bind); // the catch assigns the binding
                    AnalyzeStatements(c.Body.Statements, clauseSet);
                    if (!Flow.AlwaysExits(c.Body, _types)) everyClauseLeaves = false;
                }
                if (everyClauseLeaves) assigned.UnionWith(afterValue);
                return;
            }
            case TryExpr tr: AnalyzeExpr(tr.Value, assigned); return;
            case PostfixExpr p: AnalyzeExpr(p.Operand, assigned); return;
            case CallExpr c:
                AnalyzeExpr(c.Callee, assigned);
                foreach (var arg in c.Arguments) AnalyzeExpr(arg, assigned);
                return;
            case MemberExpr m: AnalyzeExpr(m.Target, assigned); return;
            case IndexExpr ix: AnalyzeExpr(ix.Target, assigned); AnalyzeExpr(ix.Index, assigned); return;
            case FieldByInfoExpr byInfo: AnalyzeExpr(byInfo.Target, assigned); AnalyzeExpr(byInfo.Info, assigned); return;
            case PayloadByInfoExpr pb: AnalyzeExpr(pb.Target, assigned); AnalyzeExpr(pb.Variant, assigned); AnalyzeExpr(pb.Field, assigned); return;
            case ComptimeIfExpr cif: AnalyzeExpr(cif.Condition, assigned); AnalyzeExpr(cif.Then, assigned); AnalyzeExpr(cif.Else, assigned); return;
            case VariantInitExpr vi:
                AnalyzeExpr(vi.Target, assigned); AnalyzeExpr(vi.Variant, assigned);
                foreach (var fld in vi.Fields) AnalyzeExpr(fld.Value, assigned);
                foreach (var r in vi.Rounds) AnalyzeInitRound(r, assigned);
                return;
            case CastExpr cs: AnalyzeExpr(cs.Operand, assigned); return;
            case TypeTestExpr tt: AnalyzeExpr(tt.Operand, assigned); return;
            case RangeExpr r: AnalyzeExpr(r.Low, assigned); AnalyzeExpr(r.High, assigned); return;
            case SliceRangeExpr sr:
                if (sr.Low is not null) AnalyzeExpr(sr.Low, assigned);
                if (sr.High is not null) AnalyzeExpr(sr.High, assigned);
                return;
            case ArrayLitExpr arr: foreach (var e in arr.Elements) AnalyzeExpr(e, assigned); return;
            case TupleLitExpr tu: foreach (var e in tu.Elements) AnalyzeExpr(e, assigned); return;
            case StructInitExpr si:
                foreach (var fld in si.Fields) AnalyzeExpr(fld.Value, assigned);
                foreach (var r in si.Rounds) AnalyzeInitRound(r, assigned);
                return;
            case WithExpr w: AnalyzeExpr(w.Target, assigned); foreach (var fld in w.Fields) AnalyzeExpr(fld.Value, assigned); return;
            case InterpolatedStringExpr fs:
                foreach (var seg in fs.Segments) if (seg is InterpHole h) AnalyzeExpr(h.Expr, assigned);
                return;
            // The names of an if-let/while-let are assigned where they are in scope: the branch
            // or the body, whose sets are cloned from this one right after the condition.
            case LetCondExpr lc:
                AnalyzeExpr(lc.Initializer, assigned);
                AddPatternBindings(lc.Pattern, assigned);
                return;
            case IfExpr iff:
            {
                // As the statement's (07 §1.5): each branch from what was assigned before it,
                // and behind the 'if' what BOTH assigned — or what the one assigned that
                // completes, where the other gives 'never'. (Both ran on one set before, so
                // what only one branch assigned counted behind the 'if'.)
                HashSet<Symbol> thenSet;
                if (iff.Condition is LetCondExpr lc)
                {
                    AnalyzeExpr(lc.Initializer, assigned);
                    thenSet = Clone(assigned);
                    AddPatternBindings(lc.Pattern, thenSet);
                }
                else
                {
                    AnalyzeExpr(iff.Condition, assigned);
                    thenSet = Clone(assigned);
                }
                AnalyzeExpr(iff.Then, thenSet);
                var elseSet = Clone(assigned);
                AnalyzeExpr(iff.Else, elseSet);
                var thenLeaves = _types.TypeOf(iff.Then) is NeverType;
                var elseLeaves = _types.TypeOf(iff.Else) is NeverType;
                if (thenLeaves && elseLeaves) return;
                assigned.UnionWith(thenLeaves ? elseSet : elseLeaves ? thenSet : Intersect(thenSet, elseSet));
                return;
            }
            // A value block in an expression: its statements in order, on the set as it stands.
            case BlockExpr block:
                assigned.UnionWith(AnalyzeStatements(block.Block.Statements, Clone(assigned)));
                return;
            case LoopExpr loop:
            {
                // The body runs at least once, and only a break leaves: what is assigned
                // after the loop is what every break of it saw. No break: nothing follows it.
                var frame = new LoopFrame(loop.Label);
                var end = InFrame(frame, () => AnalyzeStatements(loop.Body.Statements, Clone(assigned)));
                assigned.UnionWith(frame.Exits.Count == 0 ? end : frame.Exits.Aggregate(Intersect));
                return;
            }
            case LambdaExpr lam:
            {
                // Captures have to be definitely assigned AT THE CREATION SITE: analyze the body
                // with a snapshot of the current set plus the lambda's own parameters.
                var lamSet = Clone(assigned);
                foreach (var p in lam.Parameters)
                {
                    if (_types.RefOf(p) is { } ps) lamSet.Add(ps);
                    if (p.Pattern is not null) AddPatternBindings(p.Pattern, lamSet);
                }
                // Its loops are its own.
                var outerFrames = _loopFrames;
                _loopFrames = new();
                if (lam.Body is Block lb) AnalyzeStatements(lb.Statements, lamSet);
                else if (lam.Body is Expr le) AnalyzeExpr(le, lamSet);
                _loopFrames = outerFrames;
                return;
            }
            case MatchExpr ma:
                AnalyzeExpr(ma.Scrutinee, assigned);
                foreach (var arm in ma.Arms)
                {
                    var armSet = Clone(assigned);
                    AddPatternBindings(arm.Pattern, armSet);
                    if (arm.Guard is not null) AnalyzeExpr(arm.Guard, armSet);
                    if (arm.Body is Expr ae) AnalyzeExpr(ae, armSet);
                    else if (arm.Body is Block ab) AnalyzeStatements(ab.Statements, armSet);
                }
                return;
            // Literals, this and @ident are no reads.
        }
    }

    // Pattern-bound variables count as assigned inside the arm, because the match assigns them.
    private void AddPatternBindings(Pattern pattern, HashSet<Symbol> set)
    {
        switch (pattern)
        {
            case BindingPattern b: if (_types.RefOf(b) is { } s) set.Add(s); return;
            case TypePattern tp: if (_types.RefOf(tp) is { } ts) set.Add(ts); return;
            case TypeSetPattern tsp: if (_types.RefOf(tsp) is { } tss) set.Add(tss); return;
            case VariantPattern v:
                foreach (var sub in v.TupleElements ?? []) AddPatternBindings(sub, set);
                foreach (var f in v.StructFields ?? [])
                {
                    if (f.Pattern is not null) AddPatternBindings(f.Pattern, set);
                    else if (_types.RefOf(f) is { } fs) set.Add(fs);
                }
                return;
            case ArrayPattern ap: foreach (var sub in ap.Elements) AddPatternBindings(sub, set); return;
            case RestPattern rp: if (_types.RefOf(rp) is { } rs) set.Add(rs); return;
            case TuplePattern t: foreach (var sub in t.Elements) AddPatternBindings(sub, set); return;
            case OrPattern o: if (o.Alternatives.Length > 0) AddPatternBindings(o.Alternatives[0], set); return;
        }
    }

    private static HashSet<Symbol> NewSet() => new(ReferenceEqualityComparer.Instance);
    private static HashSet<Symbol> Clone(HashSet<Symbol> s) => new(s, ReferenceEqualityComparer.Instance);
    private static HashSet<Symbol> Intersect(HashSet<Symbol> a, HashSet<Symbol> b)
    {
        var r = NewSet();
        foreach (var x in a) if (b.Contains(x)) r.Add(x);
        return r;
    }
}
