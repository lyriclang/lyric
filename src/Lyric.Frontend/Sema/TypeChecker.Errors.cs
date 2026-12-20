using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>
    /// A <c>throws</c> clause: a SET of types that conform to <c>Error</c>
    /// (<c>LYR-SEM0030</c>), each named once (<c>LYR-SEM0137</c>); the bare form is
    /// <c>Error</c>. The resolved set is recorded for the exception analysis — not for a
    /// coroutine function, whose clause describes the pulls of the coroutine it returns.
    /// </summary>
    private void CheckThrowsClause(FunctionDecl fn, SymbolTable scope)
    {
        if (fn.Throws is not { } clause) return;
        var seen = new List<(LyrType Type, Span Span)>();
        foreach (var node in clause.Types)
        {
            var t = ResolveType(node, scope);
            if (t.IsError) continue;
            if (!IsThrowable(t))
                _de.Report("LYR-SEM0030", Severity.Error, node.Span,
                    $"'{TypeFacts.Display(t)}' in 'throws' does not conform to 'Error' — what is thrown is an 'Error'");
            if (seen.FirstOrDefault(s => LyrType.Equal(s.Type, t)) is { Type: not null } first)
                _de.Report("LYR-SEM0137", Severity.Error, node.Span,
                    $"'{TypeFacts.Display(t)}' is named twice in 'throws' — a set names each type once",
                    new DiagnosticNote(first.Span, "named first here"));
            else seen.Add((t, node.Span));
            if (TypeFacts.SymbolOf(t) is { } thrown) _result.BindRef(node, thrown);
        }
        _result.RecordDeclaredThrows(fn, ClauseSetOf(fn));
        if (DeclaredThrowsOf(fn).Length > 0) _result.RecordThrowsAtCall(fn);
    }

    /// <summary>
    /// A <c>throws</c> behind a return type that may carry a set of its own — a task, a coroutine,
    /// under any <c>?</c> — says whose it is: <c>(Task&lt;int&gt; throws E)</c>
    /// returns a task that may end in the error, <c>(Task&lt;int&gt;) throws E</c> throws itself.
    /// Without the parentheses the clause was the function's, and who meant the task's learned it
    /// from a mismatch between the body's value and the return type, with no word about the
    /// clause. A function type as the return type is the parser's to see (<c>LYR-PAR0056</c>):
    /// what a name means is not. Said once per clause — a type is resolved again wherever it is
    /// used — and answered every time, so that the type is the same wherever it is asked.
    /// </summary>
    private bool LeavesOpenWhoseThrows(LyrType returned, bool grouped, ThrowsClause clause)
    {
        if (grouped) return false;
        var carrier = returned;
        while (carrier is Optional optional) carrier = optional.Inner; // '?Task<int> throws E' is '?(Task<int> throws E)' as a type
        var what = carrier switch
        {
            CoroutineOf { Throws.Length: 0 } => "coroutine",
            GenericInstance { Definition: var held, Throws: null } when _task is not null && ReferenceEquals(held, _task) => "task",
            _ => null, // nothing to carry a set, or one that carries its own already: '?(Task<int> throws A) throws B'
        };
        if (what is null) return false;
        if (!_whoseAsked.Add(clause)) return true;
        var type = TypeFacts.Display(returned);
        _de.Report("LYR-SEM0165", Severity.Error, clause.Span,
            $"this 'throws' stands behind '{type}', which may carry a set of its own — it could be the {what}'s or the function's",
            DiagnosticNote.Help($"'({type} throws …)' returns a {what} that may end in the error; '({type}) throws …' throws itself"));
        return true;
    }

    /// <summary>The clauses <see cref="LeavesOpenWhoseThrows"/> has spoken about.</summary>
    private readonly HashSet<ThrowsClause> _whoseAsked = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The set a function type or a lambda writes, under a declaration's rules:
    /// every type throwable (<c>LYR-SEM0030</c>), each named once (<c>LYR-SEM0137</c>), the bare form
    /// <c>Error</c>. Reported once per clause — a parameter's type is resolved again through its
    /// function's type at every call.
    /// </summary>
    private LyrType[] ResolveThrownSet(ThrowsClause clause, SymbolTable scope)
    {
        if (clause.Types.Length == 0) return _error is { } root ? [new NamedRef(root)] : [];
        var report = _checkedSets.Add(clause);
        var set = new List<(LyrType Type, Span Span)>();
        foreach (var node in clause.Types)
        {
            var t = ResolveType(node, scope);
            if (t.IsError) continue;
            if (report && !IsThrowable(t))
                _de.Report("LYR-SEM0030", Severity.Error, node.Span,
                    $"'{TypeFacts.Display(t)}' in 'throws' does not conform to 'Error' — what is thrown is an 'Error'");
            if (set.FindIndex(s => LyrType.Equal(s.Type, t)) is var first && first >= 0)
            {
                if (report)
                    _de.Report("LYR-SEM0137", Severity.Error, node.Span,
                        $"'{TypeFacts.Display(t)}' is named twice in 'throws' — a set names each type once",
                        new DiagnosticNote(set[first].Span, "named first here"));
                continue;
            }
            set.Add((t, node.Span));
            if (report && TypeFacts.SymbolOf(t) is { } named) _result.BindRef(node, named);
        }
        return set.Select(s => s.Type).ToArray();
    }

    /// <summary>The clause a written type's set is checked as, one per node, so its diagnostics
    /// come once however often the type is resolved.</summary>
    private readonly Dictionary<ThrowingType, ThrowsClause> _writtenSets = new(ReferenceEqualityComparer.Instance);

    /// <summary>The written sets whose diagnostics are out (<see cref="ResolveThrownSet"/>).</summary>
    private readonly HashSet<ThrowsClause> _checkedSets = new(ReferenceEqualityComparer.Instance);

    /// <summary>A set after a substitution: <c>never</c> names nothing — <c>throws E</c> at
    /// <c>E = never</c> is no clause —, an entry bound to a set names its members, and two entries
    /// bound to one type are one.</summary>
    internal static LyrType[] ThrownAfter(IEnumerable<LyrType> substituted)
    {
        var set = new List<LyrType>();
        foreach (var entry in substituted)
            foreach (var t in entry is ThrownSet several ? several.Members : [entry])
                if (t is not NeverType && !set.Any(s => LyrType.Equal(s, t))) set.Add(t);
        return set.ToArray();
    }

    /// <summary>What a function's clause names, resolved — the bare form as <c>Error</c>,
    /// nothing without a clause. What its BODY may throw, a coroutine's included.</summary>
    private LyrType[] ClauseSetOf(FunctionDecl fn)
    {
        if (fn.Throws is not { } clause) return [];
        if (clause.Types.Length == 0) return _error is { } root ? [new NamedRef(root)] : [];
        return clause.Types.Select(t => ResolveType(t, _comp.Builtins)).Where(t => !t.IsError).ToArray();
    }

    /// <summary>What a CALL of this function may throw: the clause's set — except for a coroutine
    /// function, whose clause belongs to the coroutine it returns (<see cref="CoroutineThrowsOf"/>):
    /// its call builds a frame and runs nothing.</summary>
    private LyrType[] DeclaredThrowsOf(FunctionDecl fn) =>
        CoroutineShape.IsCoroutine(fn) && ResolveType(fn.ReturnType!, _comp.Builtins) is CoroutineOf ? [] : ClauseSetOf(fn);

    /// <summary>What a <c>throw</c> throws conforms to <c>Error</c>: a
    /// struct, a class or an enum that conforms, an interface value of it or of a child of it, a
    /// type parameter constrained to it.</summary>
    private void CheckThrown(LyrType thrown, Span span)
    {
        if (!IsThrowable(thrown))
            _de.Report("LYR-SEM0030", Severity.Error, span,
                $"cannot throw '{TypeFacts.Display(thrown)}' — what is thrown conforms to 'Error'");
    }

    /// <summary>The root as a type, for the exception analysis.</summary>
    internal LyrType? ErrorRoot => _error is null ? null : new NamedRef(_error);

    /// <summary><c>std.task</c>'s <c>Cancelled</c>, what a yield of a body throws at close.</summary>
    internal LyrType? CancelledType => _cancelled is null ? null : new NamedRef(_cancelled);

    private bool IsThrowable(LyrType t) =>
        _error is null || ThrownCoveredBy(t, new NamedRef(_error), _currentModule);

    /// <summary>The expression a <c>try</c> marks, the marks taken off: <c>try f();</c> is the
    /// call statement it marks, as the statement rules see it.</summary>
    internal static Expr Unmarked(Expr expr)
    {
        while (expr is TryExpr tried) expr = tried.Value;
        return expr;
    }

    /// <summary>
    /// Whether an element of a thrown set — a <c>throws</c> entry, a <c>catch</c> type — covers a
    /// thrown type: it IS that type, on the instance —
    /// <c>Box&lt;int&gt;</c> is not <c>Box&lt;string&gt;</c> — or an interface the type conforms
    /// to, <c>Error</c> covering everything thrown. Asked at <paramref name="at"/>, the module the
    /// site stands in: a conformance from an extend block counts where it is seen. A shape — an
    /// array, an optional, a function — conforms to nothing.
    /// </summary>
    internal bool ThrownCoveredBy(LyrType thrown, LyrType element, ModuleSymbol? at)
    {
        if (thrown.IsError || element.IsError || thrown is NeverType) return true;
        if (LyrType.Equal(thrown, element)) return true;
        // An open join covers each of its parts, and is covered where both of them are.
        if (IsOpenJoin(element) && element is GenericInstance covering
            && (ThrownCoveredBy(thrown, covering.Arguments[0], at) || ThrownCoveredBy(thrown, covering.Arguments[1], at)))
            return true;
        if (IsOpenJoin(thrown) && thrown is GenericInstance joined)
            return ThrownCoveredBy(joined.Arguments[0], element, at) && ThrownCoveredBy(joined.Arguments[1], element, at);
        // An associated type is thrown through its bound, 'type Error :: [Error]'.
        if (thrown is not (NamedRef or GenericInstance or TypeParamType or PrimitiveType or AssocOf)) return false;
        if (TypeFacts.SymbolOf(element) is not { Kind: TypeSymbolKind.Interface } iface) return false;
        var saved = _currentModule;
        _currentModule = at ?? saved;
        try { return Satisfies(thrown, iface, element); }
        finally { _currentModule = saved; }
    }

    /// <summary>
    /// The clauses of a try, in order: each bound in a scope of its own and held against the
    /// clauses above it before <paramref name="body"/> checks it. A clause without a type
    /// gets the set that reaches it first — what <paramref name="tried"/> throws past every try
    /// inside it, less what the clauses above take whole — so a match in its body can be exhaustive
    /// over it.
    /// </summary>
    private void CheckClauses(Node tried, CatchClause[] clauses, SymbolTable scope, Action<CatchClause, SymbolTable> body)
    {
        for (var i = 0; i < clauses.Length; i++)
        {
            var above = clauses[..i];
            if (clauses[i].TakesAll)
            {
                var escaping = Escaping(tried);
                var reaching = escaping.Where(t => !above.Any(c => TakesWhole(c, t))).ToArray();
                _result.RecordCatchSet(clauses[i], reaching);
                // The clauses above take every type the block throws: this one is dead (a
                // warning). A block that throws nothing at all has its own
                // sentence, for all its clauses (LYR-SEM0139).
                if (reaching.Length == 0 && escaping.Length > 0)
                    _de.Report("LYR-SEM0171", Severity.Warning, KeywordSpan(clauses[i]),
                        "nothing reaches this clause — the clauses above take every type the block throws "
                        + $"({string.Join(", ", escaping.Select(t => $"'{TypeFacts.Display(t)}'"))}); remove it");
            }
            var catchScope = BindCatch(clauses[i], scope);
            CheckAgainstAbove(clauses[i], above);
            // Its binding tells of the record while its own body runs (06 §4).
            var binding = clauses[i].BindingName is not null ? _result.RefOf(clauses[i]) as LocalSymbol : null;
            if (binding is not null) _askable.Add(binding);
            body(clauses[i], catchScope);
            if (binding is not null) _askable.Remove(binding);
        }
    }

    /// <summary>What reaches a clause without a type: what the sites under the try throw
    /// past every try inside it — the exception analysis's own walk, run muted, so there is one
    /// notion of a site — less what the clauses above take whole.</summary>
    private LyrType[] Escaping(Node tried)
    {
        using (_de.Mute())
            return new ExceptionAnalyzer(_comp, _result, _de, ThrownCoveredBy, ErrorRoot, CancelledType).Escaping(tried, _currentModule);
    }

    /// <summary>The word <c>catch</c> of a clause, for a diagnostic about the clause as a whole.</summary>
    private static Span KeywordSpan(CatchClause clause) =>
        new(clause.Span.File, clause.Span.Start, Math.Min(clause.Span.End, clause.Span.Start + "catch".Length));

    /// <summary>
    /// The type of a binding that carries a set: where only ONE type can
    /// arrive, the binding is that type — its fields and its variants are there, as in a typed
    /// clause —; with several, or none, it is the root, and the set is what a rethrow and a match
    /// ask.
    /// </summary>
    private LyrType BindingOf(LyrType[] set) =>
        // An open join is several types under one name: no type for a value.
        set is [var one] && !one.IsError && !IsOpenJoin(one) ? one : _error is not null ? new NamedRef(_error) : LyrType.Error;

    /// <summary>The types a clause names: its type, or its set's; none for the clause without a type.</summary>
    private LyrType[] CaughtTypes(CatchClause clause) =>
        clause.BindingTypes.Length > 0 ? _result.CatchSet(clause) ?? []
        : _result.CatchType(clause) is { } caught ? [caught] : [];

    /// <summary>Does a clause take every value of a type — the type itself, or an interface it
    /// conforms to, among what the clause names; everything, for the clause without a type?</summary>
    private bool TakesWhole(CatchClause clause, LyrType thrown) =>
        clause.TakesAll || CaughtTypes(clause).Any(c => ThrownCoveredBy(thrown, c, _currentModule));

    /// <summary>
    /// A clause against the clauses above it: a type caught a second time is refused
    /// (<c>LYR-SEM0141</c>), and so is one a type caught before it takes whole — an interface it
    /// conforms to, <c>Error</c> — since no value of it can reach the clause
    /// (<c>LYR-SEM0142</c>). Within a set the same holds from left to right. A clause below the one
    /// without a type is SEM0035's, and not asked again.
    /// </summary>
    private void CheckAgainstAbove(CatchClause clause, CatchClause[] above)
    {
        if (above.Any(c => c.TakesAll)) return;
        var nodes = clause.BindingTypes.Length > 0 ? clause.BindingTypes : clause.BindingType is { } one ? [one] : [];
        var mine = CaughtTypes(clause);
        if (mine.Length != nodes.Length) return;
        var before = above.SelectMany(CaughtTypes).ToList();
        for (var i = 0; i < mine.Length; i++)
        {
            var t = mine[i];
            if (t.IsError) continue;
            if (before.FirstOrDefault(b => LyrType.Equal(b, t)) is not null)
                _de.Report("LYR-SEM0141", Severity.Error, NodeSpan(nodes[i]),
                    $"'{TypeFacts.Display(t)}' is caught twice — one clause per type");
            else if (before.FirstOrDefault(b => !b.IsError && ThrownCoveredBy(t, b, _currentModule)) is { } taker)
                _de.Report("LYR-SEM0142", Severity.Error, NodeSpan(nodes[i]),
                    $"no '{TypeFacts.Display(t)}' reaches this — '{TypeFacts.Display(taker)}' is caught before it, "
                    + $"and every '{TypeFacts.Display(t)}' is one");
            before.Add(t);
        }
    }

    /// <summary>
    /// The <c>try</c> family as an expression. A mark is worth its operand,
    /// and so is <c>try!</c> — an error panics. <c>try?</c> is worth <c>?T</c>, never flattened: "the
    /// call failed" stays apart from "the call gave null". The expression form is worth its operand
    /// or the value of the clause that took the error, unified like the arms of a <c>match</c>.
    /// </summary>
    private LyrType CheckTry(TryExpr tried, SymbolTable scope, LyrType? expected)
    {
        if (tried.Kind != TryKind.Propagate)
        {
            var signed = CheckSignedTry(tried, scope, expected);
            // Clauses after 'try?' or 'try!' were refused by the parser (PAR0051); they are checked
            // all the same, so nothing downstream meets a body without types.
            CheckClauses(tried.Value, tried.Catches, scope, (clause, catchScope) => ClauseValue(clause, catchScope, null, valueless: true));
            return signed;
        }

        var operand = CheckExpr(tried.Value, scope, expected);
        if (tried.Catches.Length == 0) return operand;

        // With a context every part checks against it and the expression HAS it, as an 'if' or a
        // 'match' expression does (§6.9); without one the parts unify.
        var context = expected is not null && !expected.IsError;
        if (context) CheckAssignable(tried.Value, operand, expected!, tried.Value.Span);
        var values = new List<LyrType> { operand };
        var valueSpans = new List<Span> { tried.Value.Span };
        var valueless = TypeFacts.IsVoid(operand);
        CheckClauses(tried.Value, tried.Catches, scope, (clause, catchScope) =>
        {
            if (ClauseValue(clause, catchScope, context ? expected : null, valueless) is { } value)
            {
                values.Add(value);
                valueSpans.Add(clause.Span);
            }
        });
        return context ? expected! : UnifyArms(values, tried.Span, "a 'try' expression's value and its clauses", valueSpans);
    }

    /// <summary><c>try?</c> and <c>try!</c>: worth <c>?T</c> unflattened, and the value.</summary>
    private LyrType CheckSignedTry(TryExpr tried, SymbolTable scope, LyrType? expected)
    {
        if (tried.Kind == TryKind.Force) return CheckExpr(tried.Value, scope, expected);
        var value = CheckExpr(tried.Value, scope, expected is Optional wanted ? wanted.Inner : null);
        if (value.IsError) return value;
        // Over an operand that never gives a value the form would be worth '?never' — always null,
        // and 'never' stands only as a return type.
        if (value is NeverType)
            return Report(tried.KeywordSpan, "LYR-SEM0145",
                "'try?' over an expression that never gives a value would be worth '?never' — and 'never' stands only as a return type");
        if (!TypeFacts.IsVoid(value)) return new Optional(value);
        // Nothing to make optional: as a statement it drops the error, and that is all it does.
        return ReferenceEquals(_statementValue, tried) ? value : Report(tried.KeywordSpan, "LYR-SEM0140",
            "'try?' over an expression without a value has nothing to make optional — it stands "
            + "as a statement, where it drops the error");
    }

    /// <summary>A clause of the expression form, bound: the body a value block whose tail is the
    /// clause's value. A body without a tail leaves — by return, throw, break or continue — unless
    /// the expression has no value at all; leaving, it contributes nothing (<c>null</c>).</summary>
    private LyrType? ClauseValue(CatchClause clause, SymbolTable catchScope, LyrType? expected, bool valueless)
    {
        var savedTail = _tailExpected;
        _tailExpected = valueless ? null : expected;
        CheckBlock(clause.Body, catchScope);
        _tailExpected = savedTail;

        if (clause.Body.Tail is { } tail)
        {
            var value = _result.TypeOf(tail.Expr);
            if (expected is not null && !valueless) CheckAssignable(tail.Expr, value, expected, tail.Span);
            return value;
        }
        if (valueless || Flow.AlwaysExits(clause.Body, _result)) return null;
        _de.Report("LYR-SEM0033", Severity.Error, clause.Span,
            "a clause of a 'try' expression delivers its value — end it in a tail expression without ';', "
            + "or leave on every path");
        return null;
    }

    /// <summary>A clause's binding in a scope of its own: the type it names, checked to be an error;
    /// the root for a set, which the binding carries besides, and for a clause without a type.</summary>
    private SymbolTable BindCatch(CatchClause clause, SymbolTable scope)
    {
        var catchScope = new SymbolTable(scope);
        LyrType bt;
        if (clause.BindingTypes.Length > 0)
        {
            // The set form: every type an error; the binding an 'Error' that carries the
            // set — what it may hold, asked by a rethrow and a match, not a second type.
            var set = new List<LyrType>();
            foreach (var node in clause.BindingTypes)
            {
                var caught = ResolveType(node, scope);
                if (!caught.IsError && !IsThrowable(caught))
                    _de.Report("LYR-SEM0030", Severity.Error, node.Span,
                        $"cannot catch '{TypeFacts.Display(caught)}' — what is caught conforms to 'Error'");
                if (TypeFacts.SymbolOf(caught) is { } named) _result.BindRef(node, named); // for the editor
                set.Add(caught);
            }
            _result.RecordCatchSet(clause, set.ToArray());
            bt = BindingOf(set.ToArray()); // 'catch (e in A)' is 'catch (e: A)'
        }
        else if (clause.BindingType is not null)
        {
            bt = ResolveType(clause.BindingType, scope);
            if (!bt.IsError && !IsThrowable(bt))
                _de.Report("LYR-SEM0030", Severity.Error, clause.BindingType.Span,
                    $"cannot catch '{TypeFacts.Display(bt)}' — what is caught conforms to 'Error'");
            if (TypeFacts.SymbolOf(bt) is { } caught)
                _result.BindRef(clause.BindingType, caught); // for the lowering and the editor
            _result.RecordCatchType(clause, bt);
        }
        else bt = BindingOf(_result.CatchSet(clause) ?? []); // what reaches it: one type, or the root

        // A clause with a NAME scopes it; a clause with a TYPE needs the symbol either way,
        // because the lowering reads the resolved catch type off it — 'catch (_: Boom)' used to
        // leave the clause unbound and took the lowering down with an internal error (#115),
        // which was the exact form the SEM0071 note recommends. The '_' symbol is declared
        // nowhere, so the body cannot reach it, and the warning analyzer skips the name.
        if (clause.BindingName is not null || clause.BindingType is not null)
        {
            var local = new LocalSymbol(clause.BindingName ?? "_", bt, false, clause);
            if (clause.BindingName is not null) catchScope.TryDeclare(local);
            _result.BindRef(clause, local); // for definite-assignment analysis: the catch assigns the binding
        }
        return catchScope;
    }

}
