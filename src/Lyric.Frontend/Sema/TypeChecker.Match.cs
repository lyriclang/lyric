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
    /// An <c>if</c> as an expression, with flow narrowing in both branches, like the statement form.
    /// </summary>
    /// <remarks>
    /// <para>Without the narrowing, <c>if (a == null) 0 else a</c> would be a type error
    /// (<c>LYR-SEM0001</c>) although the statement form <c>if (a == null) { return 0; } return a;</c>
    /// works next to it, for the same proof about the same value.</para>
    /// </remarks>
    private LyrType CheckIfExpr(IfExpr iff, SymbolTable scope, LyrType? expected = null)
    {
        var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
        LyrType thenT;
        LyrType elseT;

        if (iff.Condition is LetCondExpr letCond)
        {
            var thenScope = BindLetCondition(letCond, scope, "'if let'");
            thenT = CheckExpr(iff.Then, thenScope, expected);
            _narrowed = new Dictionary<Symbol, LyrType>(snapshot, ReferenceEqualityComparer.Instance);
            elseT = CheckExpr(iff.Else, scope, expected);
        }
        else
        {
            CheckCondition(iff.Condition, scope);

            var (thenFacts, elseFacts) = NarrowingFacts(iff.Condition);
            Apply(thenFacts);
            thenT = CheckExpr(iff.Then, scope, expected);

            // Back to the state BEFORE the then branch: what held there is precisely what does not hold
            // in the else branch.
            _narrowed = new Dictionary<Symbol, LyrType>(snapshot, ReferenceEqualityComparer.Instance);
            Apply(elseFacts);
            elseT = CheckExpr(iff.Else, scope, expected);
        }

        _narrowed = snapshot;

        // Both branches give nothing: so does the 'if' (06 §9 rule 2), whatever its position
        // wants — as a 'match' whose arms all leave is 'never' there too.
        if (thenT is NeverType && elseT is NeverType) return LyrType.Never;

        // With a context the arms check AGAINST it and the expression HAS it (§3.1/§6.9 since
        // 2.1): an unsuffixed literal arm adapts, and each arm meets the context as an
        // ordinary assignment. Unification among the arms is the contextless rule.
        if (expected is not null && !expected.IsError)
        {
            CheckAssignable(iff.Then, thenT, expected, iff.Then.Span);
            CheckAssignable(iff.Else, elseT, expected, iff.Else.Span);
            return expected;
        }

        return Unify(iff.Then, thenT, iff.Else, elseT, iff.Span);
    }

    /// <summary>
    /// A value block where an expression is wanted — a branch of an 'if' expression, the
    /// right of '??'. It is worth its tail. Without one it gives no value: 'never' when every
    /// path through it leaves — 'return', 'throw', 'break', 'continue' — and nothing otherwise,
    /// which a position that wants a value refuses.
    /// </summary>
    private LyrType CheckBlockExpr(BlockExpr block, SymbolTable scope, LyrType? expected)
    {
        var wanted = expected is null || expected.IsError || expected is NeverType || TypeFacts.IsVoid(expected) ? null : expected;
        var savedTail = _tailExpected;
        _tailExpected = wanted;
        CheckBlock(block.Block, scope);
        _tailExpected = savedTail;

        if (block.Block.Tail is { } tail) return _result.TypeOf(tail.Expr);
        if (Flow.AlwaysExits(block.Block, _result)) return LyrType.Never;
        if (wanted is null) return LyrType.Void;
        _de.Report("LYR-SEM0033", Severity.Error, block.Span,
            "this block stands where a value is wanted — end it in a tail expression without ';', or leave on every path");
        return LyrType.Error;
    }

    /// <summary>
    /// A <c>null</c> branch makes the other one optional: <c>if (c) 5 else null</c> is <c>?int</c>.
    /// Yields <c>null</c> when neither side is the <c>null</c> literal.
    ///
    /// <para>The case does not go through <c>IsAssignable</c> in EITHER direction: <c>null</c> is no
    /// <c>int</c>, and <c>int</c> is no <c>null</c>. The widening rule <c>T</c> to <c>?T</c> applies
    /// only where a target type already stands — an assignment, a parameter, a return. In an arm
    /// unification there is none; the result type arises here.</para>
    ///
    /// <para>One function rather than two, because the <c>if</c> expression and the <c>match</c>
    /// expression have separate unifications.</para>
    /// </summary>
    private static LyrType? WidenAgainstNull(LyrType a, LyrType b)
    {
        if (a is NullType && b is not NullType) return b is Optional ? b : new Optional(b);
        if (b is NullType && a is not NullType) return a is Optional ? a : new Optional(a);
        return null;   // the null/null case too: there the `Equal` above already decided
    }

    private LyrType Unify(Expr ae, LyrType a, Expr be, LyrType b, Span span)
    {
        if (LyrType.Equal(a, b)) return a;
        if (a.IsError) return b;
        if (b.IsError) return a;
        // A diverging branch contributes nothing (§6.9): 'if (c) v else throw e' is the type of 'v'.
        if (a is NeverType) return b;
        if (b is NeverType) return a;

        // A `null` branch makes the other one optional: `if (c) 5 else null` is `?int`.
        //
        // The case does not go through `IsAssignable` in either direction: `null` is not `int`, and
        // `int` is not `null`. The widening rule `T` -> `?T` applies only where a target type already
        // stands — an assignment, a parameter, a return. In an arm unification there is none.
        //
        // `?T` against `T` needs no line of its own: `IsAssignable` carries the widening there,
        // because one of the two sides is the finished target type.
        if (WidenAgainstNull(a, b) is { } widened) return widened;

        // Symmetrically adapt an untyped numeric literal (or pure literal expression) when the other
        // branch has a concrete numeric type and the literal fits it.
        if (TypeFacts.IsNumeric(a) && a is PrimitiveType pa && LiteralAdaptsTo(be, pa))
        {
            AdaptLiteralType(be, pa);
            return a;
        }
        if (TypeFacts.IsNumeric(b) && b is PrimitiveType pb && LiteralAdaptsTo(ae, pb))
        {
            AdaptLiteralType(ae, pb);
            return b;
        }

        if (IsAssignable(be, b, a, coercionSite: false)) return a;
        if (IsAssignable(ae, a, b, coercionSite: false)) return b;
        var aText = TypeFacts.Display(a);
        var bText = TypeFacts.Display(b);
        _de.Report(new Diagnostic("LYR-SEM0016", Severity.Error, be.Span,
            $"incompatible branch types: '{aText}' vs '{bText}'")
        {
            PrimaryLabel = $"found '{bText}' here",
            Labels = ae.Span.File.IsValid ? [new LabeledSpan(ae.Span, $"first branch has type '{aText}' here")] : null,
        });
        return a;
    }

    private List<LyrType> CheckMatch(Node match, Expr scrutinee, MatchArm[] arms, SymbolTable scope, bool asExpression,
        LyrType? expected = null, List<Span>? armSpans = null, List<Expr?>? armExprs = null)
    {
        var st = CheckExpr(scrutinee, scope);
        var bodies = new List<LyrType>();
        var valueless = new List<MatchArm>();
        var patternsClean = true;
        foreach (var arm in arms)
        {
            var armScope = new SymbolTable(scope);
            var before = _de.Diagnostics.Count;
            BindPattern(arm.Pattern, st, armScope);
            if (_de.Diagnostics.Count > before) patternsClean = false;
            if (arm.Guard is not null) CheckCondition(arm.Guard, armScope);
            switch (arm.Body)
            {
                case Block b:
                {
                    var savedTail = _tailExpected;
                    _tailExpected = asExpression ? expected : null;
                    CheckBlock(b, armScope);
                    _tailExpected = savedTail;

                    if (b.Tail is { } tail)
                    {
                        // A block arm WITH a tail delivers the tail's value (§6.9): it takes part
                        // in the unification exactly as an expression arm does. In a match
                        // STATEMENT the value goes nowhere, so the tail is held to the expression
                        // statement rule — a bare value there is the same mistake as 'x;'.
                        var tt = _result.TypeOf(tail.Expr);
                        if (!asExpression)
                        {
                            // An 'if', a 'match' or a 'loop' standing last is the statement it
                            // would be anywhere in the block (the tail rule): no bare value.
                            if (Unmarked(tail.Expr) is not (CallExpr or AssignExpr or ThrowExpr or ErrorExpr or MacroCallExpr
                                or IfExpr or MatchExpr or LoopExpr))
                                _de.Report("LYR-SEM0022", Severity.Error, tail.Span,
                                    "expression statement has no effect (only calls and assignments are allowed)");
                            break;
                        }
                        if (expected is not null && !expected.IsError)
                            CheckAssignable(tail.Expr, tt, expected, tail.Span);
                        bodies.Add(tt);
                        armSpans?.Add(tail.Span);
                        armExprs?.Add(tail.Expr);
                        break;
                    }

                    // Without a tail a block has no value. One that leaves on every path —
                    // 'return', 'throw', 'break', 'continue' — contributes nothing to the
                    // unification; one that runs to its end is worth nothing, which is decided
                    // below, when the other arms are known.
                    if (asExpression && !Flow.AlwaysExits(b, _result)) valueless.Add(arm);
                    break;
                }
                case Expr e:
                    var bt = CheckExpr(e, armScope, expected);
                    // With a context the arm checks AGAINST it (§3.1/§6.9 since 2.1): a
                    // literal arm adapts, a misfit is the assignment error at the arm.
                    if (expected is not null && !expected.IsError)
                        CheckAssignable(e, bt, expected, e.Span);
                    bodies.Add(bt);
                    armSpans?.Add(e.Span);
                    armExprs?.Add(e);
                    break;
            }
        }
        // A block arm that neither delivers a value nor leaves. In a match nobody takes a value
        // from — every arm such a block, or a call that gives none — it is an arm like the
        // others, and the match is worth nothing. Beside an arm that does deliver one, or where
        // the position wants a value, it is the mistake.
        if (valueless.Count > 0)
        {
            var wanted = expected is not null && !expected.IsError && expected is not NeverType && !TypeFacts.IsVoid(expected);
            if (wanted || bodies.Any(t => !t.IsError && t is not NeverType && !TypeFacts.IsVoid(t)))
                foreach (var arm in valueless)
                    _de.Report("LYR-SEM0033", Severity.Error, arm.Span,
                        "a block arm of a match expression delivers the arm's value — end it in a tail "
                        + "expression without ';', or leave on every path");
            else
            {
                bodies.Add(LyrType.Void);
                armExprs?.Add(null);
            }
        }

        // Faulty patterns would only produce follow-up noise, so exhaustiveness is skipped then.
        if (patternsClean && !st.IsError)
            CheckExhaustiveness(match, st, arms, CatchSetOf(scrutinee));
        return bodies;
    }

    // --- exhaustiveness: enum variants, bool and ?T are enumerated, while open types (int, string,
    // --- …) need a '_' or binding arm. Guards do not count. ---

    /// <summary>
    /// An arm no value reaches is a warning (Rust's <c>unreachable_patterns</c>): every
    /// arm after an unguarded arm that matches everything, and an unguarded arm that repeats a
    /// unit variant, a literal or <c>null</c> an unguarded arm above already tests. A warning
    /// and not an error, as the specification says; a typo in a bare name gets this beside the
    /// unused binding it leaves.
    /// </summary>
    private void CheckReachability(LyrType scrutinee, MatchArm[] arms)
    {
        MatchArm? everything = null;
        var tested = new Dictionary<string, MatchArm>(StringComparer.Ordinal);
        foreach (var arm in arms)
        {
            if (everything is { } above)
            {
                _de.Report("LYR-SEM0112", Severity.Warning, arm.Pattern.Span,
                    "unreachable arm: the arm above matches every value", new DiagnosticNote(above.Pattern.Span, "this one"));
                continue;
            }

            if (ExactKey(arm.Pattern) is { } key)
            {
                if (tested.TryGetValue(key, out var earlier))
                {
                    _de.Report("LYR-SEM0112", Severity.Warning, arm.Pattern.Span,
                        $"unreachable arm: '{key}' is matched by an arm above", new DiagnosticNote(earlier.Pattern.Span, "this one"));
                    continue;
                }
                if (arm.Guard is null) tested[key] = arm;
            }

            if (arm.Guard is null && IsIrrefutable(arm.Pattern, scrutinee)) everything = arm;
        }
    }

    /// <summary>A pattern that tests one value and nothing else, as its text: a unit variant,
    /// a literal, <c>null</c>. Anything with a binding or a payload is not one.</summary>
    private string? ExactKey(Pattern pattern) => pattern switch
    {
        // a constant's value is not known to the check, so two of them are never one
        VariantPattern v when _result.RefOf(v) is GlobalSymbol => null,
        VariantPattern { TupleElements: null, StructFields: null } v => "." + v.Path[^1],
        LiteralPattern { Literal: NullLiteralExpr } => "null",
        LiteralPattern { Literal: IntLiteralExpr n } => n.Value.ToString(),
        LiteralPattern { Literal: UnaryExpr { Operator: UnaryOp.Neg, Operand: IntLiteralExpr n } } => "-" + n.Value,
        LiteralPattern { Literal: StringLiteralExpr s } => "\"" + s.Value + "\"",
        LiteralPattern { Literal: CharLiteralExpr c } => "'" + char.ConvertFromUtf32(c.CodePoint) + "'",
        LiteralPattern { Literal: BoolLiteralExpr b } => b.Value ? "true" : "false",
        _ => null,
    };

    private void CheckExhaustiveness(Node match, LyrType scrutinee, MatchArm[] arms, LyrType[]? set = null)
    {
        CheckReachability(scrutinee, arms);
        var pats = new List<Pattern>();
        foreach (var arm in arms)
            if (arm.Guard is null) Flatten(arm.Pattern, pats);
        _nonExhaustive = null;
        var missing = set is not null ? MissingFromSet(set, pats, scrutinee) : MissingCases(scrutinee, pats);
        if (missing.Count == 0)
        {
            _result.MarkMatchExhaustive(match);
            return;
        }
        // The witness is the point: a name for what is missing beats a count of it. "no arm
        // matches 'Some(false)'" says which value falls through and what to write; "missing
        // case(s): 'Some'" said only that something about 'Some' was wrong, and for a nested
        // payload it was not even that.
        var what = missing is ["_"]
            ? "add a '_' or binding arm to cover the remaining values"
            : missing is [var only]
                ? $"no arm matches '{only}'"
                : $"no arm matches {string.Join(", ", missing.Select(m => $"'{m}'"))}";
        var matchAt = match switch
        {
            MatchExpr me => me.Scrutinee.Span,
            MatchStmt ms => ms.Scrutinee.Span,
            _ => match.Span,
        };
        if (_nonExhaustive is { } open)
            _de.Report("LYR-SEM0050", Severity.Error, matchAt,
                $"match on '{TypeFacts.Display(scrutinee)}' is not exhaustive — {what}",
                DiagnosticNote.Help($"'{open.Name}' is '@NonExhaustive': a later version of its package may add to it, "
                                   + "so a match outside that package covers it with a '_' or binding arm"));
        else
            _de.Report("LYR-SEM0050", Severity.Error, matchAt,
                $"match on '{TypeFacts.Display(scrutinee)}' is not exhaustive — {what}");
    }

    /// <summary>The set a catch binding carries, when the scrutinee is one: the binding
    /// of a set clause or of a clause without a type — a 'let', so it holds what the clause took.</summary>
    private LyrType[]? CatchSetOf(Expr scrutinee) =>
        scrutinee is IdentifierExpr id && _result.RefOf(id) is LocalSymbol { Declaration: CatchClause clause } binding
        // A binding of ONE type is that type, and is matched as a value of it.
        && (_error is null || binding.Type is NamedRef { Symbol: var root } && ReferenceEquals(root, _error))
            ? _result.CatchSet(clause)
            // A type-set pattern's 'let' binding carries its set as a clause's does.
            : scrutinee is IdentifierExpr held
              && _result.RefOf(held) is LocalSymbol { Declaration: TypeSetPattern { Types.Length: > 1 } pattern, IsMutable: false }
                ? _result.TypeSet(pattern) : null;

    /// <summary>What the arms leave of a catch binding's set: every type of the set no
    /// unguarded type pattern covers — the type itself, or an interface it conforms to — as the
    /// pattern to add. A default covers all of it.</summary>
    private List<string> MissingFromSet(LyrType[] set, List<Pattern> pats, LyrType scrutinee)
    {
        if (pats.Any(p => IsIrrefutable(p, scrutinee, nested: false))) return [];
        var tested = pats.OfType<TypePattern>().Select(p => _result.TypeTested(p)).OfType<LyrType>()
            .Concat(pats.OfType<TypeSetPattern>().SelectMany(p => _result.TypeSet(p) ?? [])).ToList();
        return set.Where(t => !tested.Any(u => ThrownCoveredBy(t, u, _currentModule)))
            .Select(t => $"_: {TypeFacts.Display(t)}").ToList();
    }

    private static void Flatten(Pattern p, List<Pattern> into)
    {
        if (p is OrPattern o) foreach (var a in o.Alternatives) Flatten(a, into);
        else into.Add(p);
    }

    /// <summary>
    /// What the arms leave uncovered, as WITNESS PATTERNS: values written the way a pattern is
    /// written, so the answer names what to add rather than what is wrong. Empty means exhaustive.
    ///
    /// <para>Exact where it answers at all. A variant with ONE payload field recurses into that
    /// field, so <c>Some(true)</c> and <c>None</c> over an <c>Opt&lt;bool&gt;</c> report
    /// <c>Some(false)</c>. A variant with several fields is reported as a whole when nothing
    /// covers it and considered covered otherwise — a partial answer per column needs the
    /// pattern matrix, and a witness that turns out to BE covered is worse than none.</para>
    ///
    /// <para><paramref name="nested"/> travels with the meaning of a bare name: at the top of a
    /// match a name over a <c>?T</c> leaves <c>null</c> uncovered, inside a payload it binds the
    /// whole optional and covers it (§7.6).</para>
    /// </summary>
    private List<string> MissingCases(LyrType type, List<Pattern> pats, bool nested = false)
    {
        if (pats.Any(p => IsIrrefutable(p, type, nested))) return [];
        switch (type)
        {
            case Optional o:
            {
                var missing = new List<string>();
                if (!pats.Any(IsNullPattern)) missing.Add("null");
                // Below a level a name binds what stands there, an optional included, and covers
                // it. 'null' is the outermost level's only: a present 'null' under it has no
                // pattern of its own, so what is missing there is '_'.
                var deeper = o.Inner is Optional;
                var below = MissingCases(o.Inner, pats.Where(p => !IsNullPattern(p)).ToList(), nested || deeper);
                missing.AddRange(deeper && below.Count > 0 ? ["_"] : below);
                return missing;
            }
            case PrimitiveType { Kind: PrimitiveKind.Bool }:
            {
                var missing = new List<string>();
                if (!pats.Any(p => p is LiteralPattern { Literal: BoolLiteralExpr { Value: true } })) missing.Add("true");
                if (!pats.Any(p => p is LiteralPattern { Literal: BoolLiteralExpr { Value: false } })) missing.Add("false");
                return missing;
            }
            case ArrayOf array:
                return MissingArrayCases(array, pats);
            case SliceOf view:
                return MissingArrayCases(new ArrayOf(view.Element), pats);
            case InlineArrayOf inline:
                return MissingArrayCases(new ArrayOf(inline.Element), pats, inline.Length);
            case TupleOf tuple:
                return MissingTupleCases(tuple, pats);
            default:
                // '@NonExhaustive': outside the package that declares it, a later version
                // may add one more — which only a default covers, as it covers an open type
                if (EnumDefOf(type) is { Declaration: EnumDecl ed } enumTs)
                    return [.. MissingVariants(type, ed, enumTs, pats), .. ForeignNonExhaustive(enumTs, ed.Attributes)];
                // A sealed interface's conformers are a closed set: type patterns
                // cover it; an open interface needs the default.
                if (TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Interface } sealedIface && IsSealed(sealedIface))
                    return [.. MissingConformers(sealedIface, pats),
                        .. ForeignNonExhaustive(sealedIface, ((InterfaceDecl)sealedIface.Declaration!).Attributes)];
                return ["_"]; // an open type is coverable only by a default
        }
    }

    /// <summary>
    /// A TUPLE scrutinee: <c>match ((e, m))</c> over <c>(E, int)</c>.
    ///
    /// <para>There was no case for this at all, so a tuple fell to the default and demanded a
    /// <c>_</c> arm however completely the arms covered it. The lowering has known the form since
    /// 4.4; only the coverage did not.</para>
    ///
    /// <para>DECIDED ONLY WHERE THE DISTINCTIONS LIVE IN ONE COLUMN, and that restriction is the
    /// point rather than an oversight. With one refutable column the other columns are wildcards
    /// in every row, so coverage of the tuple IS coverage of that column — the reduction is exact.
    /// With two, it is not: <c>(A, true)</c> beside <c>(B, false)</c> covers each column and
    /// leaves <c>(A, false)</c> open, so checking columns independently would ACCEPT a match with
    /// a hole. Deciding that properly is the pattern matrix of Maranget's algorithm, and half of
    /// one would be worse than none — a wrong "exhaustive" removes the last arm's test in the
    /// lowering, which turns a missing case into whatever the previous arm did.</para>
    ///
    /// <para>So two or more testing columns keep today's answer: a <c>_</c> or binding arm. That
    /// refuses a match a person may see as complete, which is a cost — but it is the cost that was
    /// already being paid for every tuple, and nothing that compiles today stops compiling.</para>
    /// </summary>
    private List<string> MissingTupleCases(TupleOf tuple, List<Pattern> pats)
    {
        var rows = pats.OfType<TuplePattern>()
            .Where(t => t.Elements.Length == tuple.Elements.Length)
            .ToList();
        if (rows.Count == 0) return ["_"];

        var testing = new List<int>();
        for (var i = 0; i < tuple.Elements.Length; i++)
        {
            var element = tuple.Elements[i];
            if (rows.Any(r => !IsIrrefutable(r.Elements[i], element, nested: true)))
                testing.Add(i);
        }

        // Every row is wildcards throughout: the first one already matches everything.
        if (testing.Count == 0) return [];
        if (testing.Count > 1) return ["_"];

        var column = testing[0];
        var missing = MissingCases(tuple.Elements[column],
            rows.Select(r => r.Elements[column]).ToList(), nested: true);

        return missing.Select(m => TupleWitness(m, column, tuple.Elements.Length)).ToList();
    }

    /// <summary>A hole in one column, written as the tuple it stands for: <c>(_, E.B, _)</c>. The
    /// witness is what makes the diagnostic worth reading, so it keeps its shape here too.</summary>
    private static string TupleWitness(string missing, int column, int arity)
    {
        var parts = new string[arity];
        for (var i = 0; i < arity; i++) parts[i] = i == column ? missing : "_";
        return "(" + string.Join(", ", parts) + ")";
    }

    /// <summary>
    /// <c>["_"]</c> where <paramref name="ts"/> — an enum, a sealed interface — carries
    /// <c>@NonExhaustive</c> of <c>std.core</c> and the match stands outside the package
    /// that declares it; the type is named in <see cref="_nonExhaustive"/> for the diagnostic.
    /// The attribute is read from the declaring module's scope: that module may be checked after
    /// this match, and its attributes bound only then.
    /// </summary>
    private List<string> ForeignNonExhaustive(TypeSymbol ts, AttributeNode[] attributes)
    {
        if (attributes.Length == 0 || _currentModule is not { Path: [var here, ..] }
            || _coreMembers?.LookupLocal("NonExhaustive") is not TypeSymbol marker
            || _comp.Modules.FirstOrDefault(m => DeclaredInModule(ts, m)) is not { Path: [var package, ..] } declaring
            || package == here)
            return [];
        Symbol? Named(AttributeNode a) => a.Path is [var name]
            ? declaring.Members.Lookup(name)
            : _comp.FindModule(a.Path[..^1])?.Members.LookupLocal(a.Path[^1]);
        if (!attributes.Any(a => (_result.RefOf(a) ?? Named(a)) is var found
                                 && ReferenceEquals(found is ImportBindingSymbol shell ? shell.Target : found, marker)))
            return [];
        _nonExhaustive = ts;
        return ["_"];
    }

    /// <summary>The <c>@NonExhaustive</c> type the last coverage question left a default open for.</summary>
    private TypeSymbol? _nonExhaustive;

    /// <summary>The variants no arm covers, each as a witness. A variant with one payload field
    /// is followed into that field, which is where a nested hole usually is.</summary>
    private List<string> MissingVariants(LyrType type, EnumDecl ed, TypeSymbol enumTs, List<Pattern> pats)
    {
        var subst = type is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        var missing = new List<string>();

        foreach (var variant in ed.Variants)
        {
            var rows = pats.Where(p => NamesVariant(p, variant.Name, enumTs)).ToList();
            if (rows.Count == 0) { missing.Add(WitnessOf(variant)); continue; }
            if (rows.Any(p => CoveredVariant(p, type, enumTs) == variant.Name)) continue;

            // One payload field: the hole is inside it, and the recursion names it.
            if (variant.TupleFields is { Length: 1 } fields)
            {
                var column = new List<Pattern>();
                foreach (var row in rows)
                    if (row is VariantPattern { TupleElements: [var only] }) Flatten(only, column);
                var fieldType = Substitute(ResolveType(fields[0], enumTs.Members), subst);
                foreach (var witness in MissingCases(fieldType, column, nested: true))
                    missing.Add($".{variant.Name}({witness})");
                continue;
            }

            missing.Add(WitnessOf(variant));
        }
        return missing;
    }

    /// <summary>Does this pattern name that variant at all — covering it or only partly?</summary>
    private bool NamesVariant(Pattern p, string variant, TypeSymbol enumTs) => p switch
    {
        VariantPattern v => v.Path[^1] == variant,
        _ => false,
    };

    /// <summary>A variant written as a pattern, with its payload left open — in the dotted form,
    /// since a bare name would be a binding.</summary>
    private static string WitnessOf(EnumVariant variant) => variant switch
    {
        { TupleFields: { } tuple } => $".{variant.Name}({string.Join(", ", tuple.Select(_ => "_"))})",
        { StructFields: not null } => "." + variant.Name + " { … }",
        _ => "." + variant.Name,
    };

    /// <summary>
    /// The lengths an array match leaves open. An arm whose fixed positions all bind without
    /// testing covers its length exactly, or every length from there up when it carries a rest;
    /// the answer is the smallest length nothing covers, written as a pattern.
    /// </summary>
    private List<string> MissingArrayCases(ArrayOf array, List<Pattern> pats, int? fixedLength = null)
    {
        var exact = new HashSet<int>();
        var open = int.MaxValue; // the smallest length from which on everything is covered

        foreach (var p in pats)
        {
            if (p is not ArrayPattern ap) continue;
            var positions = ap.Elements.Where(e => e is not RestPattern).ToArray();

            // A test inside a position says nothing about the LENGTH class: '[0, y]' covers
            // some arrays of length two, not all of them.
            if (!positions.All(e => IsIrrefutable(e, array.Element, nested: true))) continue;

            if (ap.Elements.Any(e => e is RestPattern)) open = Math.Min(open, positions.Length);
            else exact.Add(positions.Length);
        }

        // An inline array has one length: only that class needs covering.
        if (fixedLength is { } only)
            return exact.Contains(only) || only >= open ? []
                : [only == 0 ? "[]" : "[" + string.Join(", ", Enumerable.Repeat("_", only)) + "]"];

        for (var n = 0; n < open && n <= 64; n++)
            if (!exact.Contains(n))
                return [n == 0 ? "[]" : "[" + string.Join(", ", Enumerable.Repeat("_", n)) + "]"];

        return [];
    }

    // Which variant does this pattern cover completely, with an irrefutable payload?
    private string? CoveredVariant(Pattern p, LyrType scrutinee, TypeSymbol enumTs)
    {
        switch (p)
        {
            case VariantPattern v when VariantOf(enumTs, v.Path[^1]) is { } ev
                && VariantCovered(v, ev, scrutinee, enumTs):
                return ev.Name;
            default:
                return null;
        }
    }

    private bool VariantCovered(VariantPattern v, EnumVariantSymbol ev, LyrType scrutinee, TypeSymbol enumTs)
    {
        var variant = (EnumVariant)ev.Declaration!;
        var subst = scrutinee is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        if (v.TupleElements is { } elems)
        {
            if (variant.TupleFields is not { } fields || fields.Length != elems.Length) return false;
            for (var i = 0; i < elems.Length; i++)
                if (!IsIrrefutable(elems[i], Substitute(ResolveType(fields[i], enumTs.Members), subst), nested: true))
                    return false;
            return true;
        }
        if (v.StructFields is { } fps)
        {
            if (variant.StructFields is null) return false;
            foreach (var fp in fps)
            {
                if (fp.Pattern is null) continue; // the short form only binds, so it is irrefutable
                var fd = Array.Find(variant.StructFields, f => f.Name == fp.Name);
                if (fd is null || !IsIrrefutable(fp.Pattern, Substitute(ResolveType(fd.Type, enumTs.Members), subst), nested: true))
                    return false;
            }
            return true;
        }
        return variant.TupleFields is null && variant.StructFields is null; // a qualified unit variant
    }

    // Does this pattern match EVERY value of the type?
    private bool IsIrrefutable(Pattern p, LyrType type, bool nested = false)
    {
        switch (p)
        {
            case WildcardPattern:
                return true;
            case OrPattern o:
                return o.Alternatives.Any(a => IsIrrefutable(a, type, nested));
            case BindingPattern b:
                // At the top a name binds the present half of a '?T' and leaves null uncovered;
                // nested it binds the whole optional (BindPattern) and covers it.
                if (type is Optional opt) return nested && BindsWholeOptional(b, opt);
                return true; // a bare name binds, always
            // An array pattern only covers everything when it tests no length: '[..]' and
            // '[..rest]' match every array, anything else asks how many elements there are.
            case ArrayPattern ap:
                return ap.Elements is [RestPattern];
            case TuplePattern t:
                if (type is not TupleOf tt || tt.Elements.Length != t.Elements.Length) return false;
                for (var i = 0; i < t.Elements.Length; i++)
                    if (!IsIrrefutable(t.Elements[i], tt.Elements[i], nested: true)) return false;
                return true;
            case VariantPattern v:
                if (EnumDefOf(type) is { Declaration: EnumDecl ed } enumTs)
                    return ed.Variants.Length == 1 && VariantOf(enumTs, v.Path[^1]) is { } ev
                        && VariantCovered(v, ev, type, enumTs);
                return StructDestructureIrrefutable(v, type);
            default:
                return false; // a literal or a range
        }
    }

    /// <summary>Whether the one name of a pattern is the file's import binding of that struct under
    /// another name: <c>Q</c> of <c>import m { P as Q }</c>. The name is looked up in the file's own
    /// scope; a block's import is not seen here.</summary>
    private bool NamesThroughImport(VariantPattern v, TypeSymbol def)
    {
        if (v.Path.Length != 1) return false;
        foreach (var module in _comp.Modules)
            if (_comp.AstOf(module).Span.File == v.Span.File
                && module.Members.LookupLocal(v.Path[0]) is ImportBindingSymbol binding
                && ReferenceEquals(binding.Target, def))
                return true;
        return false;
    }

    /// <summary>Whether the path of a pattern is a type alias, seen from the file's own scope, that
    /// stands for the matched type <paramref name="type"/> of <paramref name="def"/>.</summary>
    private bool NamesThroughAlias(VariantPattern v, LyrType type, TypeSymbol def)
    {
        foreach (var module in _comp.Modules)
            if (_comp.AstOf(module).Span.File == v.Span.File)
                return PathNamesMatched(v, v.Path.Length, module.Members, type, def, out _);
        return false;
    }

    private bool StructDestructureIrrefutable(VariantPattern v, LyrType type)
    {
        var (def, subst) = DefinitionOf(type);
        // The pattern has to name this very struct; the name it is written with may be an alias.
        if (def is null || v.StructFields is null
            || (v.Path[^1] != def.Name && !NamesThroughImport(v, def) && !NamesThroughAlias(v, type, def))) return false;
        foreach (var fp in v.StructFields)
        {
            if (fp.Pattern is null) continue;
            if (def.Members.LookupLocal(fp.Name) is not FieldSymbol fs) return false;
            if (!IsIrrefutable(fp.Pattern, Substitute(FieldType(fs), subst), nested: true)) return false;
        }
        return true;
    }

    private LyrType UnifyArms(List<LyrType> bodies, Span span, string what = "match arms",
        IReadOnlyList<Span>? armSpans = null, IReadOnlyList<Expr?>? armExprs = null)
    {
        if (bodies.Count == 0) return LyrType.Error;
        var result = bodies[0];
        var firstAt = armSpans is { Count: > 0 } ? armSpans[0] : default;
        var adaptablePrefix = new List<int>();
        if (armExprs is { Count: > 0 } && armExprs[0] is { } firstExpr && IsUntypedNumericExpr(firstExpr))
            adaptablePrefix.Add(0);
        for (var i = 1; i < bodies.Count; i++)
        {
            if (bodies[i].IsError) continue;
            if (result.IsError)
            {
                result = bodies[i];
                firstAt = armSpans is not null && i < armSpans.Count ? armSpans[i] : default;
                adaptablePrefix.Clear();
                if (armExprs is not null && i < armExprs.Count && armExprs[i] is { } e0 && IsUntypedNumericExpr(e0))
                    adaptablePrefix.Add(i);
                continue;
            }
            // A diverging arm ('throw', 'panic') contributes nothing (§6.9): it never delivers a
            // value the others would have to agree with. All arms diverging is 'never'.
            if (bodies[i] is NeverType) continue;
            if (result is NeverType)
            {
                result = bodies[i];
                firstAt = armSpans is not null && i < armSpans.Count ? armSpans[i] : default;
                adaptablePrefix.Clear();
                if (armExprs is not null && i < armExprs.Count && armExprs[i] is { } e1 && IsUntypedNumericExpr(e1))
                    adaptablePrefix.Add(i);
                continue;
            }
            if (LyrType.Equal(result, bodies[i]))
            {
                if (adaptablePrefix.Count > 0)
                {
                    if (armExprs is not null && i < armExprs.Count && armExprs[i] is { } sameExpr && IsUntypedNumericExpr(sameExpr))
                        adaptablePrefix.Add(i);
                    else
                        adaptablePrefix.Clear();
                }
                continue;
            }
            if (WidenAgainstNull(result, bodies[i]) is { } widened) { result = widened; adaptablePrefix.Clear(); continue; }
            if (TypeFacts.IsNumeric(result) && result is PrimitiveType pr
                && armExprs is not null && i < armExprs.Count && armExprs[i] is { } armExpr && LiteralAdaptsTo(armExpr, pr))
            {
                AdaptLiteralType(armExpr, pr);
                adaptablePrefix.Clear();
                continue;
            }
            if (TypeFacts.IsNumeric(bodies[i]) && bodies[i] is PrimitiveType pi
                && armExprs is not null && adaptablePrefix.Count > 0
                && adaptablePrefix.All(k => k < armExprs.Count && armExprs[k] is { } ek && LiteralAdaptsTo(ek, pi)))
            {
                foreach (var k in adaptablePrefix) AdaptLiteralType(armExprs[k]!, pi);
                result = bodies[i];
                firstAt = armSpans is not null && i < armSpans.Count ? armSpans[i] : firstAt;
                adaptablePrefix.Clear();
                continue;
            }
            var mismatchAt = armSpans is not null && i < armSpans.Count && armSpans[i].File.IsValid ? armSpans[i] : span;
            var expectedText = TypeFacts.Display(result);
            var actualText = TypeFacts.Display(bodies[i]);
            _de.Report(new Diagnostic("LYR-SEM0016", Severity.Error, mismatchAt,
                $"{what} have incompatible types: '{expectedText}' vs '{actualText}'")
            {
                PrimaryLabel = mismatchAt == span ? null : $"found '{actualText}' here",
                Labels = firstAt.File.IsValid && firstAt != mismatchAt
                    ? [new LabeledSpan(firstAt, $"first arm has type '{expectedText}' here")]
                    : null,
            });
            break;
        }
        return result;
    }

    // Pattern bindings: every form types its bindings against the scrutinee type. Non-null patterns
    // on a ?T match against T ('null => …, u => u.name'), and errors poison their sub-bindings, so arm
    // bodies do not cascade.
    /// <summary>
    /// <c>let (a, b) = pair;</c>
    ///
    /// <para>The initializer has to yield a tuple of matching arity; the names are bound by the same
    /// routine a <c>match</c> arm uses. Two ways to bind names from a pattern would be two
    /// opportunities for different answers.</para>
    /// </summary>
    private void CheckDestructuring(DestructuringStmt stmt, SymbolTable scope)
    {
        var declared = stmt.Type is null ? null : ResolveType(stmt.Type, scope);
        var actual = CheckExpr(stmt.Initializer, scope, declared);

        if (declared is not null) CheckBindingAssignable(stmt.Initializer, actual, declared, stmt.Span, stmt.Type);
        var source = declared ?? actual;

        if (source.IsError) return; // already reported

        // A FAILED DESTRUCTURING STILL BINDS ITS NAMES, at the error type. Without it the names
        // do not exist at all, and every use of them downstream is a second diagnostic about the
        // first one's consequence: 'let (a, b) = 5;' answered SEM0058 and then "unknown
        // identifier 'a'" and "unknown identifier 'b'", of which only the first was the mistake.
        // BindPattern poisons a whole pattern from an error scrutinee, nesting included.
        if (source is not TupleOf tuple)
        {
            Report(stmt.Initializer.Span, "LYR-SEM0058",
                $"cannot destructure '{TypeFacts.Display(source)}' — only tuples can be taken apart");
            BindPattern(stmt.Pattern, LyrType.Error, scope, stmt.IsMutable);
            return;
        }

        if (tuple.Elements.Length != stmt.Pattern.Elements.Length)
        {
            Report(stmt.Pattern.Span, "LYR-SEM0058",
                $"the pattern binds {stmt.Pattern.Elements.Length} name(s), but "
                + $"'{TypeFacts.Display(tuple)}' has {tuple.Elements.Length} element(s)");
            BindPattern(stmt.Pattern, LyrType.Error, scope, stmt.IsMutable);
            return;
        }

        BindPattern(stmt.Pattern, tuple, scope, stmt.IsMutable);
    }

    private void BindPattern(Pattern pattern, LyrType scrutinee, SymbolTable scope,
        bool mutable = false, bool nested = false)
    {
        if (scrutinee.IsError) { BindPoison(pattern, scope); return; }

        // A non-null pattern over a '?T' matches against 'T' (§7.6) — with one exception: a NAME
        // in nested position ('Some(v)' over 'Opt<?int>', '(a, b)' over '(?int, int)') binds the
        // '?T' as it is and covers it. At the top of a match the null arm is mandatory anyway, so
        // the name after it means "the present rest" and narrows; inside a payload there is no
        // such arm, and a name that silently refused null would leave a hole no arm could name.
        // Rust's 'Some(v)' binds whatever is inside for the same reason.
        if (scrutinee is Optional opt && pattern is not (WildcardPattern or OrPattern) && !IsNullPattern(pattern)
            && !(nested && BindsWholeOptional(pattern, opt)))
        {
            // A name takes ONE level off (03 §3.2 rule 5): what stands below may be an optional
            // itself. Every other pattern asks about a value and goes on down to it.
            if (pattern is not BindingPattern)
            {
                BindPattern(pattern, opt.Inner, scope, mutable, nested);
                return;
            }
            scrutinee = opt.Inner;
        }

        switch (pattern)
        {
            case LiteralPattern lit:
                CheckLiteralPattern(lit, scrutinee, scope);
                return;

            case TypePattern tp:
            {
                // 'c: Circle': the scrutinee is an interface value, the type one it
                // may hold; the name is bound as that type.
                var tested = ResolveType(tp.Type, scope);
                _result.RecordTypeTested(tp, tested);
                if (!tested.IsError && !scrutinee.IsError)
                {
                    if (TypeFacts.SymbolOf(scrutinee) is not { Kind: TypeSymbolKind.Interface })
                        _de.Report("LYR-SEM0131", Severity.Error, tp.Span,
                            $"a type pattern asks an interface value what it holds; a '{TypeFacts.Display(scrutinee)}' is known already");
                    else CheckTestTarget(tested, tp.Type.Span);
                }
                if (tp.Name is { } bound)
                {
                    var tl = new LocalSymbol(bound, tested, mutable, tp);
                    DeclareBinding(scope, tl, tp.NameSpan);
                    _result.BindRef(tp, tl);
                }
                return;
            }

            case TypeSetPattern ts:
            {
                // 's in [Circle, Rect]': one of the types, the form of 'catch (e in [A, B])'.
                // A set of one binds as its type; a larger one as what the scrutinee holds, an
                // interface value carrying the set — a match over it covers the set, a rethrow
                // throws it.
                var interfaceValue = TypeFacts.SymbolOf(scrutinee) is { Kind: TypeSymbolKind.Interface };
                var set = new List<LyrType>();
                foreach (var node in ts.Types)
                {
                    var tested = ResolveType(node, scope);
                    set.Add(tested);
                    if (!tested.IsError && !scrutinee.IsError && interfaceValue) CheckTestTarget(tested, node.Span);
                }
                if (!scrutinee.IsError && !interfaceValue && set.Any(t => !t.IsError))
                    _de.Report("LYR-SEM0131", Severity.Error, ts.Span,
                        $"a type pattern asks an interface value what it holds; a '{TypeFacts.Display(scrutinee)}' is known already");
                _result.RecordTypeSet(ts, set.ToArray());
                if (ts.Name is { } bound)
                {
                    var held = set is [var one] ? one : scrutinee is Optional maybe ? maybe.Inner : scrutinee;
                    var tsl = new LocalSymbol(bound, held, mutable, ts);
                    DeclareBinding(scope, tsl, ts.NameSpan);
                    _result.BindRef(ts, tsl);
                }
                return;
            }

            case BindingPattern b:
                // A bare name is a binding, always. One that spells a variant of the
                // scrutinee's enum would match everything under the variant's name: refused,
                // with the spelling that tests the variant. Lyric 4 read it as the variant.
                var named = scrutinee;
                while (named is Optional deeper) named = deeper.Inner;
                if (EnumDefOf(named) is { } be && VariantOf(be, b.Name) is not null)
                    _de.Report("LYR-SEM0111", Severity.Error, b.Span,
                        $"'{b.Name}' here is a binding that matches every value, and '{be.Name}' has a variant "
                        + $"of that name — a variant is written '.{b.Name}' or '{be.Name}.{b.Name}'");
                var local = new LocalSymbol(b.Name, scrutinee, mutable, b);
                DeclareBinding(scope, local, b.Span);
                _result.BindRef(b, local); // for definite-assignment analysis
                return;

            case TuplePattern t:
                if (scrutinee is TupleOf tup && tup.Elements.Length == t.Elements.Length)
                {
                    for (var i = 0; i < t.Elements.Length; i++)
                        BindPattern(t.Elements[i], tup.Elements[i], scope, mutable, nested: true);
                    return;
                }
                Report(t.Span, "LYR-SEM0029", scrutinee is TupleOf other
                    ? $"tuple pattern has {t.Elements.Length} element(s), but '{TypeFacts.Display(scrutinee)}' has {other.Elements.Length}"
                    : $"tuple pattern cannot match '{TypeFacts.Display(scrutinee)}'");
                BindPoison(t, scope);
                return;

            case ArrayPattern ap:
                BindArrayPattern(ap, scrutinee, scope, mutable);
                return;

            case RestPattern:
                // Only inside an array pattern, where BindArrayPattern takes it; anywhere else
                // the parser never produces one.
                return;

            case VariantPattern v:
                BindVariantPattern(v, scrutinee, scope, mutable);
                return;

            case RangePattern r:
                CheckRangePattern(r, scrutinee, scope);
                return;

            case OrPattern o:
                BindOrPattern(o, scrutinee, scope, nested);
                return;
            // wildcard or error: no binding
        }
    }

    /// <summary>Is this a plain name over a '?T' in nested position — one that binds the whole
    /// optional rather than its present half?</summary>
    private static bool BindsWholeOptional(Pattern pattern, Optional opt) => pattern is BindingPattern;

    /// <summary><c>[a, b]</c> over a <c>T[]</c>: every fixed position binds a <c>T</c>, a named
    /// rest binds a <c>T[]</c> of its own. The length is a TEST, so the pattern is refutable
    /// unless it is nothing but a rest.</summary>
    private void BindArrayPattern(ArrayPattern ap, LyrType scrutinee, SymbolTable scope, bool mutable)
    {
        if (scrutinee is not (ArrayOf or SliceOf or InlineArrayOf))
        {
            Report(ap.Span, "LYR-SEM0029",
                $"array pattern cannot match '{TypeFacts.Display(scrutinee)}' — only an array has elements at positions");
            BindPoison(ap, scope);
            return;
        }
        var array = scrutinee switch
        {
            ArrayOf whole => whole,
            SliceOf view => new ArrayOf(view.Element),
            _ => new ArrayOf(((InlineArrayOf)scrutinee).Element),
        };

        foreach (var element in ap.Elements)
        {
            // '..rest' binds a view of the elements it covers, never a copy.
            if (element is RestPattern { Name: { } restName } rest)
            {
                var local = new LocalSymbol(restName, new SliceOf(array.Element, scrutinee is SliceOf { ReadOnly: true }), mutable, rest);
                DeclareBinding(scope, local, rest.Span);
                _result.BindRef(rest, local);
                continue;
            }
            if (element is RestPattern) continue;
            BindPattern(element, array.Element, scope, mutable, nested: true);
        }
    }

    private void CheckLiteralPattern(LiteralPattern lit, LyrType scrutinee, SymbolTable scope)
    {
        if (lit.Literal is NullLiteralExpr)
        {
            if (scrutinee is not Optional)
                _de.Report("LYR-SEM0029", Severity.Error, lit.Span,
                    $"'null' pattern cannot match non-nullable '{TypeFacts.Display(scrutinee)}'");
            return;
        }
        var lt = CheckExpr(lit.Literal, scope);
        if (!lt.IsError && !IsAssignable(lit.Literal, lt, scrutinee))
        {
            _de.Report("LYR-SEM0029", Severity.Error, lit.Span,
                $"literal pattern of type '{TypeFacts.Display(lt)}' cannot match '{TypeFacts.Display(scrutinee)}'");
            return;
        }
        // The literal IS of the scrutinee's type (§3.1): '1' over an 'int8' is an int8, and the
        // side table has to say so, or the lowering compares an i8 against an i64 constant.
        AdaptLiteralType(lit.Literal, scrutinee);
    }

    private void CheckRangePattern(RangePattern r, LyrType scrutinee, SymbolTable scope)
    {
        var lo = CheckExpr(r.Low, scope);
        var hi = CheckExpr(r.High, scope);
        if (lo.IsError || hi.IsError) return;
        var comparable = TypeFacts.IsNumeric(scrutinee) || scrutinee is PrimitiveType { Kind: PrimitiveKind.Char };
        if (!comparable || !IsAssignable(r.Low, lo, scrutinee) || !IsAssignable(r.High, hi, scrutinee))
        {
            _de.Report("LYR-SEM0029", Severity.Error, r.Span,
                $"range pattern of '{TypeFacts.Display(lo)}'..'{TypeFacts.Display(hi)}' cannot match '{TypeFacts.Display(scrutinee)}'");
            return;
        }
        AdaptLiteralType(r.Low, scrutinee);
        AdaptLiteralType(r.High, scrutinee);
    }

    private void BindVariantPattern(VariantPattern v, LyrType scrutinee, SymbolTable scope, bool mutable = false)
    {
        // 'Limits.most', 'config.name': a qualified name of a constant compares, as a literal does
        if (ConstantNamed(v, scope) is { } constant
            && !(EnumDefOf(scrutinee) is { } matched && VariantOf(matched, v.Path[^1]) is not null))
        {
            BindConstantPattern(v, constant, scrutinee, scope);
            return;
        }

        if (EnumDefOf(scrutinee) is { } enumTs)
        {
            // A qualified path (Shape.Circle) has to point at EXACTLY this enum, or at an alias
            // of the matched type.
            if (v.Path.Length > 1
                && !PathNamesMatched(v, v.Path.Length - 1, scope, scrutinee, enumTs, out var aliased))
            {
                Report(v.Span, "LYR-SEM0029", aliased is not null
                    ? $"pattern path '{string.Join('.', v.Path[..^1])}' names '{TypeFacts.Display(aliased)}', but the matched value is '{TypeFacts.Display(scrutinee)}'"
                    : $"pattern path '{string.Join('.', v.Path[..^1])}' does not refer to matched enum '{enumTs.Name}'");
                BindPoison(v, scope);
                return;
            }

            // A pattern's path is strings, like a NamedType's: its qualifier has no node, so
            // the import it steps through is recorded the way a type path's is — without this,
            // an import mentioned only in match arms warned as unused.
            if (v.Path.Length > 1 && scope.Lookup(v.Path[0]) is { } head)
                _binding.MarkQualifier(v.Span.File, head);
            if (VariantOf(enumTs, v.Path[^1]) is not { } ev)
            {
                Report(v.Span, "LYR-SEM0031", $"enum '{enumTs.Name}' has no variant '{v.Path[^1]}'");
                BindPoison(v, scope);
                return;
            }
            _result.BindRef(v, ev);
            BindVariantPayload(v, ev, scrutinee, enumTs, scope, mutable);
            return;
        }

        // struct and class destructuring: Point { x, y }
        var (def, subst) = DefinitionOf(scrutinee);
        if (def is null)
        {
            Report(v.Span, "LYR-SEM0029", $"pattern cannot destructure '{TypeFacts.Display(scrutinee)}'");
            BindPoison(v, scope);
            return;
        }
        if (!PathNamesMatched(v, v.Path.Length, scope, scrutinee, def, out var structAliased))
        {
            Report(v.Span, "LYR-SEM0029", structAliased is not null
                ? $"pattern names '{string.Join('.', v.Path)}', which is '{TypeFacts.Display(structAliased)}', but the matched value is '{TypeFacts.Display(scrutinee)}'"
                : $"pattern names '{string.Join('.', v.Path)}', but the matched value is '{TypeFacts.Display(scrutinee)}'");
            BindPoison(v, scope);
            return;
        }
        if (v.TupleElements is not null)
        {
            Report(v.Span, "LYR-SEM0031", $"'{def.Name}' is not an enum variant — destructure fields with '{def.Name} {{ … }}'");
            BindPoison(v, scope);
            return;
        }
        if (IsUnion(def) || IsBits(def))
        {
            Report(v.Span, "LYR-SEM0031", $"'{def.Name}' is no struct: its fields are not matched — read them one by one");
            BindPoison(v, scope);
            return;
        }
        _result.BindRef(v, def);
        foreach (var fp in v.StructFields ?? [])
        {
            if (def.Members.LookupLocal(fp.Name) is FieldSymbol fs)
            {
                Reach(fs, fp.Span); // a field named in a pattern is named
                BindFieldPattern(fp, Substitute(FieldType(fs), subst), scope, mutable);
            }
            else
            {
                _de.Report("LYR-SEM0015", Severity.Error, fp.Span, $"'{def.Name}' has no field '{fp.Name}'");
                BindPoisonField(fp, scope);
            }
        }
    }

    private void BindVariantPayload(VariantPattern v, EnumVariantSymbol ev, LyrType scrutinee,
        TypeSymbol enumTs, SymbolTable scope, bool mutable = false)
    {
        var variant = (EnumVariant)ev.Declaration!;
        var subst = scrutinee is GenericInstance gi ? SubstMap(gi) : EmptySubst;

        if (v.TupleElements is { } elems)
        {
            if (variant.TupleFields is not { } fields)
            {
                Report(v.Span, "LYR-SEM0031", variant.StructFields is not null
                    ? $"variant '{ev.Name}' has named fields — destructure with '{ev.Name} {{ … }}'"
                    : $"variant '{ev.Name}' has no payload");
                BindPoison(v, scope);
                return;
            }
            if (fields.Length != elems.Length)
            {
                Report(v.Span, "LYR-SEM0031",
                    $"variant '{ev.Name}' has {fields.Length} payload element(s), pattern has {elems.Length}");
                BindPoison(v, scope);
                return;
            }
            for (var i = 0; i < elems.Length; i++)
                BindPattern(elems[i], Substitute(ResolveType(fields[i], enumTs.Members), subst), scope, mutable, nested: true);
            return;
        }

        if (v.StructFields is { } fps)
        {
            if (variant.StructFields is not { } decls)
            {
                Report(v.Span, "LYR-SEM0031", variant.TupleFields is not null
                    ? $"variant '{ev.Name}' has a tuple payload — destructure with '{ev.Name}(…)'"
                    : $"variant '{ev.Name}' has no payload");
                BindPoison(v, scope);
                return;
            }
            foreach (var fp in fps)
            {
                if (Array.Find(decls, f => f.Name == fp.Name) is { } fd)
                {
                    BindFieldPattern(fp, Substitute(ResolveType(fd.Type, enumTs.Members), subst), scope, mutable);
                }
                else
                {
                    _de.Report("LYR-SEM0031", Severity.Error, fp.Span, $"variant '{ev.Name}' has no field '{fp.Name}'");
                    BindPoisonField(fp, scope);
                }
            }
            return;
        }

        // A qualified unit variant (Shape.Empty) must have no payload.
        if (variant.TupleFields is not null || variant.StructFields is not null)
            Report(v.Span, "LYR-SEM0031", $"variant '{ev.Name}' carries a payload — destructure it");
    }

    /// <summary>Declares a name a pattern binds, and refuses a second binding of the same name in
    /// the SAME pattern.
    ///
    /// <para>Both declaration sites used to ignore the answer, so the second binding was dropped
    /// and the first won in silence: <c>P { n = x, m = x }</c> over <c>P { n = 7, m = 9 }</c>
    /// answered 7, and <c>E.B(x, x)</c> the same. A binding the program writes and the compiler
    /// discards is the shape this project refuses on sight, and the mirror image already does —
    /// <c>LYR-SEM0070</c> refuses a duplicate field in an INITIALIZER.</para>
    ///
    /// <para>Shadowing an outer name stays legal: an arm binds into a scope of its own, and only a
    /// clash within one table reaches here. Or-pattern alternatives bind into tables of their own
    /// too, so <c>E.A(x) | E.B(x)</c> — where the name MUST repeat — is untouched.</para></summary>
    private void DeclareBinding(SymbolTable scope, LocalSymbol local, Core.Span span)
    {
        if (scope.TryDeclare(local)) return;

        _de.Report("LYR-SEM0097", Severity.Error, span,
            $"'{local.Name}' is already bound in this pattern — a name binds once, and the second "
            + "one would be dropped");
    }

    private void BindFieldPattern(FieldPattern fp, LyrType type, SymbolTable scope, bool mutable = false)
    {
        if (fp.Pattern is not null) { BindPattern(fp.Pattern, type, scope, mutable, nested: true); return; }
        var local = new LocalSymbol(fp.Name, type, mutable, fp); // short form: the field name binds
        DeclareBinding(scope, local, fp.Span);
        _result.BindRef(fp, local);
    }

    private void BindPoisonField(FieldPattern fp, SymbolTable scope)
    {
        if (fp.Pattern is not null) { BindPoison(fp.Pattern, scope); return; }
        var local = new LocalSymbol(fp.Name, LyrType.Error, false, fp);
        scope.TryDeclare(local);
        _result.BindRef(fp, local);
    }

    // Or-pattern: every alternative binds into a table of its own, and all of them have to bind the
    // same names with the same types. The bindings of the FIRST alternative become the arm scope,
    // consistently with the definite-assignment analysis, which uses alternative 0.
    private void BindOrPattern(OrPattern o, LyrType scrutinee, SymbolTable scope, bool nested = false)
    {
        if (o.Alternatives.Length == 0) return;
        var tables = new List<SymbolTable>(o.Alternatives.Length);
        foreach (var alt in o.Alternatives)
        {
            var t = new SymbolTable(scope);
            BindPattern(alt, scrutinee, t, nested: nested);
            tables.Add(t);
        }
        var reference = tables[0].Symbols.OfType<LocalSymbol>().ToList();
        for (var i = 1; i < tables.Count; i++)
        {
            var alt = tables[i].Symbols.OfType<LocalSymbol>().ToList();
            // the names one side binds and the other does not, said once for the alternative
            var unbound = reference.Select(s => s.Name).Union(alt.Select(s => s.Name))
                .Where(name => reference.All(s => s.Name != name) || alt.All(s => s.Name != name)).ToList();
            if (unbound.Count > 0)
                _de.Report("LYR-SEM0032", Severity.Error, o.Alternatives[i].Span,
                    $"or-pattern alternatives bind different variables: {string.Join(" and ", unbound.Select(n => $"'{n}'"))} "
                    + (unbound.Count == 1 ? "is" : "are") + " not bound in every alternative");
            foreach (var name in reference.Select(s => s.Name).Union(alt.Select(s => s.Name)))
            {
                var a = reference.Find(s => s.Name == name);
                var b = alt.Find(s => s.Name == name);
                if (a is null || b is null)
                    continue;
                else if (!a.Type.IsError && !b.Type.IsError && !LyrType.Equal(a.Type, b.Type))
                    _de.Report("LYR-SEM0032", Severity.Error, o.Alternatives[i].Span,
                        $"'{name}' is bound as '{TypeFacts.Display(a.Type)}' and as '{TypeFacts.Display(b.Type)}' in different or-pattern alternatives");
            }
        }
        foreach (var s in reference) scope.TryDeclare(s);

        // The arm body refers to alternative 0's symbols, so every later alternative's binding
        // node is pointed at the SAME symbol: the lowering then stores into one slot whichever
        // alternative matched, and the unused-name analysis sees one name with its uses rather
        // than a second, never-read one per alternative.
        for (var i = 1; i < o.Alternatives.Length; i++)
            RebindToCanonical(o.Alternatives[i], reference);
    }

    private void RebindToCanonical(Node? node, List<LocalSymbol> canonical)
    {
        switch (node)
        {
            case BindingPattern b when _result.RefOf(b) is LocalSymbol l:
                if (canonical.Find(c => c.Name == l.Name) is { } cb) _result.BindRef(b, cb);
                return;
            case TypePattern tp when _result.RefOf(tp) is LocalSymbol tl:
                if (canonical.Find(c => c.Name == tl.Name) is { } ctp) _result.BindRef(tp, ctp);
                return;
            case TypeSetPattern tsp when _result.RefOf(tsp) is LocalSymbol tsl:
                if (canonical.Find(c => c.Name == tsl.Name) is { } cts) _result.BindRef(tsp, cts);
                return;
            case FieldPattern { Pattern: null } f when _result.RefOf(f) is LocalSymbol l:
                if (canonical.Find(c => c.Name == l.Name) is { } cf) _result.BindRef(f, cf);
                return;
            case FieldPattern f: RebindToCanonical(f.Pattern, canonical); return;
            case TuplePattern t: foreach (var e in t.Elements) RebindToCanonical(e, canonical); return;
            case VariantPattern v:
                foreach (var e in v.TupleElements ?? []) RebindToCanonical(e, canonical);
                foreach (var f in v.StructFields ?? []) RebindToCanonical(f, canonical);
                return;
            case OrPattern o: foreach (var a in o.Alternatives) RebindToCanonical(a, canonical); return;
        }
    }

    // --- pattern helpers ---

    private static bool IsNullPattern(Pattern p) => p is LiteralPattern { Literal: NullLiteralExpr };

    private static TypeSymbol? EnumDefOf(LyrType t) => t switch
    {
        NamedRef { Symbol.Kind: TypeSymbolKind.Enum } nr => nr.Symbol,
        GenericInstance { Definition.Kind: TypeSymbolKind.Enum } gi => gi.Definition,
        _ => null
    };

    private static EnumVariantSymbol? VariantOf(TypeSymbol enumTs, string name) =>
        enumTs.Members.LookupLocal(name) as EnumVariantSymbol;

    private static (TypeSymbol? def, Dictionary<GenericParamSymbol, LyrType> subst) DefinitionOf(LyrType t) => t switch
    {
        NamedRef nr => (nr.Symbol, EmptySubst),
        GenericInstance gi => (gi.Definition, SubstMap(gi)),
        _ => (null, EmptySubst)
    };

    /// <summary>The constant a pattern's qualified name is — a type's or a module's —, or <c>null</c>.
    /// A bare name binds, and is never one.</summary>
    private GlobalSymbol? ConstantNamed(VariantPattern v, SymbolTable scope)
    {
        if (v.Path.Length < 2 || v.IsImplicit || v.TupleElements is not null || v.StructFields is not null) return null;
        var name = v.Path[^1];
        var named = ResolveNamePath(v.Path, v.Path.Length - 1, scope, v.Span) switch
        {
            ModuleSymbol module => module.Members.LookupLocal(name),
            TypeSymbol type => StaticOf(type, name, seen: true),
            _ => null,
        };
        if (named is ImportBindingSymbol binding) named = binding.Target;
        if (named is not GlobalSymbol constant || !IsConstant(constant)) return null;
        Reach(constant, v.Span);
        return constant;
    }

    private void BindConstantPattern(VariantPattern v, GlobalSymbol constant, LyrType scrutinee, SymbolTable scope)
    {
        if (scope.Lookup(v.Path[0]) is { } head) _binding.MarkQualifier(v.Span.File, head);
        _result.BindRef(v, constant);
        var type = TypeOfGlobalReference(constant, v.Span);
        if (type.IsError || scrutinee.IsError) return;
        if (type is not PrimitiveType)
            Report(v.Span, "LYR-SEM0029",
                $"a constant pattern compares a number, a char, a bool or a string; '{constant.Name}' is a '{TypeFacts.Display(type)}'");
        else if (!LyrType.Equal(type, scrutinee) && !TypeFacts.Widens(type, scrutinee))
            Report(v.Span, "LYR-SEM0029",
                $"constant pattern of type '{TypeFacts.Display(type)}' cannot match '{TypeFacts.Display(scrutinee)}'");
    }

    // Resolves the first count segments of a pattern path through the scope: modules and imports;
    // what a module step names is visible from here, or reported.
    private Symbol? ResolveNamePath(string[] path, int count, SymbolTable scope, Span span)
    {
        var cur = scope.Lookup(path[0]);
        if (cur is ImportBindingSymbol ib0) cur = ib0.Target;
        for (var i = 1; i < count && cur is not null; i++)
        {
            cur = cur is ModuleSymbol mod ? mod.Members.LookupLocal(path[i]) : null;
            Reach(cur, span);
            if (cur is ImportBindingSymbol ib) cur = ib.Target;
        }
        return cur;
    }

    /// <summary>
    /// Whether the first <paramref name="count"/> names of a pattern's path name the matched type
    /// <paramref name="matched"/> of <paramref name="scrutinee"/>. An alias is the type it names
    /// (03 §10 rule 1), expanded as it is anywhere: its parameters are the ones the matched type
    /// fixes, and the result is the matched type or it is not — <c>Opt&lt;string&gt;</c> is no
    /// <c>Opt&lt;int&gt;</c>. <paramref name="aliased"/> is what a refused alias stands for.
    /// </summary>
    private bool PathNamesMatched(VariantPattern v, int count, SymbolTable scope, LyrType scrutinee,
        TypeSymbol matched, out LyrType? aliased)
    {
        aliased = null;
        var named = ResolveNamePath(v.Path, count, scope, v.Span);
        if (named is not TypeSymbol { Kind: TypeSymbolKind.Alias } alias) return ReferenceEquals(named, matched);

        // The alias is mentioned by the path, which has no node of its own to record it on.
        _binding.MarkQualifier(v.Span.File, alias);
        _result.RecordPatternAlias(v, alias);
        var expanded = ExpandAlias(alias, DeclarationScope(alias), null, v.Span, scrutinee);
        if (expanded.IsError || scrutinee.IsError || ContainsError(scrutinee)) return true; // said where it arose
        aliased = expanded;
        return ReferenceEquals(DefinitionOf(expanded).def, matched) && LyrType.Equal(expanded, scrutinee);
    }

    private static readonly Dictionary<GenericParamSymbol, LyrType> EmptySubst = new(ReferenceEqualityComparer.Instance);

    private void BindPoison(Pattern pattern, SymbolTable scope)
    {
        switch (pattern)
        {
            case BindingPattern b:
                var lb = new LocalSymbol(b.Name, LyrType.Error, false, b);
                scope.TryDeclare(lb);
                _result.BindRef(b, lb);
                return;
            case TypePattern { Name: { } tname } tp:
                var ltp = new LocalSymbol(tname, LyrType.Error, false, tp);
                scope.TryDeclare(ltp);
                _result.BindRef(tp, ltp);
                return;
            case TypeSetPattern { Name: { } sname } tsp:
                var lts = new LocalSymbol(sname, LyrType.Error, false, tsp);
                scope.TryDeclare(lts);
                _result.BindRef(tsp, lts);
                return;
            case VariantPattern v:
                foreach (var sub in v.TupleElements ?? []) BindPoison(sub, scope);
                foreach (var f in v.StructFields ?? [])
                {
                    if (f.Pattern is not null) BindPoison(f.Pattern, scope);
                    else
                    {
                        var fl = new LocalSymbol(f.Name, LyrType.Error, false, f);
                        scope.TryDeclare(fl);
                        _result.BindRef(f, fl);
                    }
                }
                return;
            case ArrayPattern ap:
                foreach (var sub in ap.Elements)
                {
                    if (sub is RestPattern { Name: { } n } rest)
                    {
                        var lr = new LocalSymbol(n, LyrType.Error, false, rest);
                        scope.TryDeclare(lr);
                        _result.BindRef(rest, lr);
                    }
                    else BindPoison(sub, scope);
                }
                return;
            case TuplePattern t: foreach (var sub in t.Elements) BindPoison(sub, scope); return;
            case OrPattern o: if (o.Alternatives.Length > 0) BindPoison(o.Alternatives[0], scope); return;
        }
    }

}
