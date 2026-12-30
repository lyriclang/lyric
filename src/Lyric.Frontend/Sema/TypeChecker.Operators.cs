using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    private LyrType CheckUnary(UnaryExpr u, SymbolTable scope)
    {
        var t = CheckExpr(u.Operand, scope);
        if (t.IsError) return LyrType.Error;
        // An operand that gives no value leaves none to operate on: neither does the expression.
        if (t is NeverType) return LyrType.Never;
        switch (u.Operator)
        {
            case UnaryOp.Not:
                if (!TypeFacts.IsBool(t)) BadOp(u.Span, "!", t);
                return LyrType.Bool;
            case UnaryOp.Neg:
                if (TypeFacts.IsNumeric(t)) return t;
                return DesugarUnary(u, t, scope, _neg, "neg", "-") ?? BadOpType(u.Span, "-", t);
            case UnaryOp.BitNot:
                if (TypeFacts.IsInteger(t)) return t;
                return DesugarUnary(u, t, scope, _bitNot, "bitNot", "~") ?? BadOpType(u.Span, "~", t);
            case UnaryOp.FromEnd: // as an index it never reaches here: CheckIndexValue takes it
                return Report(u.Span, "LYR-SEM0114",
                    "'^n' counts from the end inside '[…]' only — as the index, or as a bound of its range");
            case UnaryOp.Place: // at a place parameter it never reaches here: CheckPlaceArgument takes it
                if (_metaPending.Count > 0) return t; // a body checked once, its call's receiver no one's yet: the rounds say it
                return _argumentMarks.Contains(u)
                    ? Report(u.Span, "LYR-SEM0157",
                        "'&' hands a place to a place parameter, and this argument's parameter takes a value")
                    : Report(u.Span, "LYR-PAR0054",
                        "'&' gives an address only where a pointer type is expected, and none is here — "
                        + "say it: 'let p: *mut T = &x;'");
            default: // PreInc and PreDec
                if (!TypeFacts.IsInteger(t)) BadIncrement(u.Span, t);
                else if (!WriteThroughIndex(u.Operand, u, scope)) return LyrType.Error;
                return t;
        }
    }

    /// <summary><c>-x</c> as <c>x.neg()</c>, <c>~x</c> as <c>x.bitNot()</c>: the one
    /// conformance, the call checked through the ordinary member path and recorded as what the
    /// operator means. <c>null</c> where no interface takes part; the caller reports.</summary>
    private LyrType? DesugarUnary(UnaryExpr u, LyrType t, SymbolTable scope, TypeSymbol? iface, string method, string opText)
    {
        if (!CanConform(t) || iface is null) return null;
        if (!Satisfies(t, iface, new NamedRef(iface)))
        {
            _de.Report("LYR-SEM0003", Severity.Error, u.Span,
                $"'{opText}' is not defined for '{TypeFacts.Display(t)}' — it comes from '{iface.Name}': "
                + $"declare the type with ':: [{iface.Name}]' and a 'fn {method}(): {TypeFacts.Display(t)}'");
            return LyrType.Error;
        }
        var member = new MemberExpr(u.Operand, method, IsOptional: false, u.Span) { MemberSpan = default };
        var call = new CallExpr(member, [], u.Span);
        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        _result.DesugarOperator(u, call);
        return type;
    }

    private LyrType BadOpType(Span span, string op, LyrType t)
    {
        BadOp(span, op, t);
        return t;
    }

    private LyrType CheckPostfix(PostfixExpr p, SymbolTable scope)
    {
        var t = CheckExpr(p.Operand, scope);
        if (t.IsError) return LyrType.Error;
        switch (p.Operator)
        {
            case PostfixOp.ForceUnwrap:
                if (t is Optional o) return o.Inner;
                ReportUnwrapOfValue(p, t);
                return t;
            default: // Inc and Dec
                if (!TypeFacts.IsInteger(t)) BadIncrement(p.Span, t);
                else if (!WriteThroughIndex(p.Operand, p, scope)) return LyrType.Error;
                return t;
        }
    }

    /// <summary>
    /// A <c>!</c> on what is no optional. On a value that is never null the mark does nothing and is
    /// a warning; the fix takes it away. A bare type parameter is opaque — an instantiation may bind
    /// it to an optional, so the mark is refused, as on <c>null</c> itself.
    /// </summary>
    private void ReportUnwrapOfValue(PostfixExpr p, LyrType t)
    {
        if (t is TypeParamType or AssocOf or NullType or NeverType or NonValueType)
        {
            _de.Report("LYR-SEM0005", Severity.Error, p.Span, $"cannot force-unwrap non-nullable '{TypeFacts.Display(t)}'");
            return;
        }
        var mark = new Span(p.Span.File, p.Span.End - 1, p.Span.End);
        _de.Report("LYR-SEM0240", Severity.Warning, mark, $"'!' does nothing here: a '{TypeFacts.Display(t)}' is never null",
            notes: [DiagnosticNote.Suggest("remove the '!'", new Replacement(mark, "", Applicability.Safe))]);
    }

    private LyrType CheckBinary(BinaryExpr b, SymbolTable scope)
    {
        // 'x == .Red': the implicit member takes the other side's type, and so does an
        // array literal, 'xs == []' (arrays compare). When the side that needs the type
        // is the left one, the right side goes first and lends its type.
        if (b.Operator is BinaryOp.Eq or BinaryOp.Ne && TakesTheOtherSidesType(b.Left) && !TakesTheOtherSidesType(b.Right))
        {
            var rightFirst = CheckExpr(b.Right, scope);
            if (_marker is not null && !rightFirst.IsError) NoteMarkerPosition(b.Left, rightFirst);
            var leftAfter = CheckExpr(b.Left, scope, rightFirst.IsError ? null : rightFirst);
            if (leftAfter.IsError || rightFirst.IsError) return LyrType.Error;
            return CheckBinaryTyped(b, leftAfter, rightFirst, scope);
        }

        var l = CheckExpr(b.Left, scope);

        // Short circuit: the right side runs only when the left is true, and for '||' only when it is
        // false. So while checking the right side, what the left proved holds: 'x != null && x > 0'
        // is well formed, because x is no longer a '?int' in the second part.
        LyrType r;
        if (b.Operator is BinaryOp.LogicalAnd or BinaryOp.LogicalOr)
        {
            var (thenFacts, elseFacts) = NarrowingFacts(b.Left);
            var snapshot = new Dictionary<Symbol, LyrType>(_narrowed, ReferenceEqualityComparer.Instance);
            Apply(b.Operator == BinaryOp.LogicalAnd ? thenFacts : elseFacts);
            r = CheckExpr(b.Right, scope);
            EndScope(snapshot);
        }
        else
        {
            r = CheckExpr(b.Right, scope, b.Operator is BinaryOp.Eq or BinaryOp.Ne && TakesTheOtherSidesType(b.Right) && !l.IsError ? l : null);
            if (_marker is not null && b.Operator is BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Ne)
            {
                // a comparison wants the other side's type on a name that is being typed
                if (!l.IsError) NoteMarkerPosition(b.Right, l);
                if (!r.IsError) NoteMarkerPosition(b.Left, r);
            }
        }

        if (l.IsError || r.IsError) return LyrType.Error;
        // An operand that gives no value fits every type: it takes the other one's, so
        // 'ok || fail("…")' is a 'bool' and '1 + unreachable()' an 'int'. '??' has its own rule for
        // a right side that gives none.
        if (b.Operator is not BinaryOp.Coalesce)
        {
            if (l is NeverType && r is NeverType) return LyrType.Never;
            if (l is NeverType) l = r;
            else if (r is NeverType) r = l;
        }
        return CheckBinaryTyped(b, l, r, scope);
    }

    /// <summary>
    /// <c>a &lt;&lt; n</c> and <c>a &gt;&gt; n</c> on two integers (03 §1.6 rule 2,
    /// as in Rust and Go): the count is an integer of ANY type, and the result has
    /// the left operand's. The two sides are not unified as an operator's are. So the left is
    /// what it would be without the shift: a literal is an <c>int</c> here — unified,
    /// <c>1 &lt;&lt; n</c> took the COUNT's type, a <c>uint8</c> that panics at eight — and the
    /// shift adapts as the literal would, wherever a literal adapts
    /// (<see cref="LiteralAdaptsTo"/>). A literal count takes the left's type where it fits it
    /// (nothing can tell, and the instruction has one type then); one that does not fit stays an
    /// <c>int</c> and panics where it runs, as every count outside the width does.
    /// </summary>
    private LyrType ShiftOf(BinaryExpr b, LyrType l, LyrType r)
    {
        if (!LyrType.Equal(l, r) && l is PrimitiveType left && LiteralAdaptsTo(b.Right, left))
            AdaptLiteralType(b.Right, left);
        return l;
    }

    private LyrType CheckBinaryTyped(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        switch (b.Operator)
        {
            case BinaryOp.In or BinaryOp.NotIn: return CheckMembership(b, r, scope);
            case BinaryOp.Add: return CheckAdd(b, l, r, scope);
            case BinaryOp.Mul: return CheckMul(b, l, r, scope);
            case BinaryOp.Sub:
                return UnifyNumeric(b.Left, l, b.Right, r)
                       ?? DesugarArithmetic(b, l, r, scope, _sub, "sub", "-")
                       ?? BadBinary(b, l, r);
            case BinaryOp.Div:
                return UnifyNumeric(b.Left, l, b.Right, r)
                       ?? DesugarArithmetic(b, l, r, scope, _div, "div", "/")
                       ?? BadBinary(b, l, r);
            case BinaryOp.Rem:
                return UnifyNumeric(b.Left, l, b.Right, r)
                       ?? DesugarArithmetic(b, l, r, scope, _rem, "rem", "%")
                       ?? BadBinary(b, l, r);
            // The wrap operators are for integers only: a float knows no wrap (IEEE has
            // its infinities) and a 'char' is not a number.
            case BinaryOp.AddWrap or BinaryOp.SubWrap or BinaryOp.MulWrap:
                if (TypeFacts.IsInteger(l) && TypeFacts.IsInteger(r))
                    return UnifyNumeric(b.Left, l, b.Right, r) ?? BadBinary(b, l, r);
                return BadBinary(b, l, r);
            // The bit operators and the shifts: integers natively, a conforming type through its
            // interface — 'BitAnd<Rhs = Self>', 'Shl<Rhs = int>'.
            case BinaryOp.BitAnd or BinaryOp.BitXor or BinaryOp.BitOr or BinaryOp.Shl or BinaryOp.Shr:
            {
                if (TypeFacts.IsInteger(l) && TypeFacts.IsInteger(r))
                    return b.Operator is BinaryOp.Shl or BinaryOp.Shr
                        ? ShiftOf(b, l, r)
                        : UnifyNumeric(b.Left, l, b.Right, r) ?? BadBinary(b, l, r);
                var (bitIface, bitMethod, bitText) = b.Operator switch
                {
                    BinaryOp.BitAnd => (_bitAnd, "bitAnd", "&"),
                    BinaryOp.BitOr => (_bitOr, "bitOr", "|"),
                    BinaryOp.BitXor => (_bitXor, "bitXor", "^"),
                    BinaryOp.Shl => (_shl, "shl", "<<"),
                    _ => (_shr, "shr", ">>"),
                };
                return DesugarArithmetic(b, l, r, scope, bitIface, bitMethod, bitText) ?? BadBinary(b, l, r);
            }
            case BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge:
                // Numerics keep their opcodes. Two chars order by scalar value (Rust, Swift) —
                // that is not a comparison with a number, which T1e refuses. Everything else
                // orders through 'Ordered' — 'string < string' included, because the stdlib
                // conforms string to Ordered<string>.
                if (UnifyNumeric(b.Left, l, b.Right, r) is not null)
                    return LyrType.Bool;
                if (TypeFacts.IsChar(l) && TypeFacts.IsChar(r))
                    return LyrType.Bool;
                // A view and a string, or two views: their bytes, in order — std.core's
                // 'compareViews', a string giving a view of itself at the argument.
                if (ComparesAsViews(l, r))
                {
                    DesugarToFreeCall(b, "compareViews", scope, b.Left, b.Right);
                    return LyrType.Bool;
                }
                CheckOrdered(b, l, r, scope);
                return LyrType.Bool;
            case BinaryOp.Eq or BinaryOp.Ne:
                // A 'void' value is nothing (03 §9.1 rule 7): there is nothing to compare.
                if (TypeFacts.IsVoid(l) || TypeFacts.IsVoid(r))
                {
                    _de.Report("LYR-SEM0003", Severity.Error, b.Span,
                        $"operator '{(b.Operator is BinaryOp.Eq ? "==" : "!=")}' is not applicable to 'void' — a 'void' value holds nothing to compare");
                    return LyrType.Bool;
                }
                // '?T == ?T', and 'x == 5' with 'x: ?int' through the coercion.
                if (OptionalEquality(l, r) is { } inner)
                {
                    CheckOptionalEquality(b, inner, scope);
                    return LyrType.Bool;
                }
                // A view and a string, or two views: equal where they hold the same bytes.
                if (ComparesAsViews(l, r))
                {
                    DesugarToFreeCall(b, "equalViews", scope, b.Left, b.Right);
                    return LyrType.Bool;
                }
                if (!LyrType.Equal(l, r) && UnifyNumeric(b.Left, l, b.Right, r) is null
                    && l is not NullType && r is not NullType)
                    BadBinary(b, l, r);
                else CheckEquatable(b, l, r, scope);
                return LyrType.Bool;
            case BinaryOp.LogicalAnd or BinaryOp.LogicalOr:
                if (!TypeFacts.IsBool(l) || !TypeFacts.IsBool(r)) BadBinary(b, l, r);
                return LyrType.Bool;
            default: // Coalesce
                return CheckCoalesce(b, l, r);
        }
    }

    /// <summary>
    /// Membership (05 §12 rule 10): <c>x in xs</c> is <c>xs.contains(x)</c> through
    /// <c>Contains&lt;T&gt;</c> — a range, an array, a view, a list, a set, a map's keys — and on a
    /// text any <c>Pattern</c>, through the text's own <c>contains</c>; <c>!in</c> is the negation.
    /// The call is checked as written and recorded for the lowering, which evaluates <c>x</c> before
    /// the container: the operands go left to right, and the call's receiver is the right one.
    /// </summary>
    private LyrType CheckMembership(BinaryExpr b, LyrType r, SymbolTable scope)
    {
        var op = b.Operator is BinaryOp.In ? "in" : "!in";
        // 'x in []': the container gives the element its type, and an empty literal has none.
        if (b.Right is ArrayLitExpr { Elements.Length: 0 })
        {
            _de.Report("LYR-SEM0060", Severity.Error, b.Right.Span,
                $"'[]' fixes no type of its own, and '{op}' asks the container for one — write it: 'let none: int[] = [];'");
            return LyrType.Bool;
        }
        var text = r is StringViewType || TypeFacts.IsString(r);
        if (!text && (_coreContains is not { } contains || ContainsElement(r, contains) is null))
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(r)}' — membership comes from "
                + "'Contains<T>' ('fn contains(x: T): bool'): a range, an array, a view, a list, a set, "
                + "a map's keys and a text have it");
            return LyrType.Bool;
        }
        // MemberSpan stays invalid: the operator text carries no member name.
        var member = new MemberExpr(b.Right, "contains", IsOptional: false, b.Span) { MemberSpan = default };
        if (TakesTheOtherSidesType(b.Right)) _typedReceiver.Add(member);
        var call = new CallExpr(member, [b.Left], b.Span);
        if (!CheckExpr(call, scope).IsError) _result.DesugarOperator(b, call);
        return LyrType.Bool;
    }

    /// <summary>The element a container is a <c>Contains</c> of: an array's or a view's through
    /// std.core's blocks, a named type's through its conformance — its own list or a block.</summary>
    private LyrType? ContainsElement(LyrType container, TypeSymbol contains)
    {
        LyrType? element = container switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,
            _ => null,
        };
        if (element is not null)
            return Satisfies(container, contains, new GenericInstance(contains, [element])) ? element : null;
        if (TypeSymbolOf(container) is not { } ts) return null;
        var ofInstance = container is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        foreach (var (instance, _, _) in ConformancesTo(ts, contains, ofInstance))
            if (instance is GenericInstance { Arguments: [var x] }) return x;
        return null;
    }

    /// <summary>The element an array literal takes where <paramref name="target"/> is expected: the
    /// <c>T</c> of the <c>FromArrayLiteral&lt;T&gt;</c> it conforms to, or <c>null</c> where it
    /// conforms to none — a named type, its instance; an array, a view and an inline array take
    /// their literals themselves.</summary>
    private LyrType? LiteralElement(LyrType target, TypeSymbol fromLiteral)
    {
        if (target is not (NamedRef or GenericInstance) || TypeSymbolOf(target) is not { } ts) return null;
        var ofInstance = target is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        foreach (var (instance, _, _) in ConformancesTo(ts, fromLiteral, ofInstance))
            if (instance is GenericInstance { Arguments: [var x] }) return x;
        return null;
    }

    /// <summary>
    /// What <c>==</c> and <c>!=</c> may compare: scalars, <c>null</c>, and every type that conforms
    /// to <c>Equatable</c>.
    /// </summary>
    /// <remarks>
    /// <para>On a conforming type the operator IS the interface method. The checker builds the call
    /// <c>a.equals(b)</c> from synthetic nodes, checks it through the ordinary member path — which
    /// settles extensions, generic instances and constraint dispatch exactly as a written call
    /// would — and records it for the lowering. No second dispatch mechanism: written as an
    /// operator, resolved as the method.</para>
    ///
    /// <para>CONFORMANCE is required, not the method alone. A type with an <c>equals</c> nobody
    /// declared as <c>Equatable</c> stays rejected — otherwise any method of that name would
    /// silently become an operator, and the diagnostic could not name the contract.</para>
    ///
    /// <para>For everything else the rule lives here as well as in the IR verifier. Without it the
    /// sema lets <c>a == b</c> through and the verifier rejects it afterwards, as a compiler crash
    /// rather than a diagnostic.</para>
    /// </remarks>
    /// <summary>The instance a conformance question about <paramref name="self"/> asks for: the
    /// bare interface where <c>Self</c> names the conformer (<c>Equatable</c>), the
    /// instance at the type where the interface is generic.</summary>
    private static LyrType SelfInstance(TypeSymbol iface, LyrType self) =>
        iface.Generics.Length == 0 ? new NamedRef(iface) : new GenericInstance(iface, [self]);

    private void CheckEquatable(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (l is NullType || r is NullType) { CheckNullTest(b, l, r); return; }

        // '[] == []': each side takes the other's type, and neither has one.
        if (b.Left is ArrayLitExpr { Elements.Length: 0 } && b.Right is ArrayLitExpr { Elements.Length: 0 })
        {
            _de.Report("LYR-SEM0060", Severity.Error, b.Span,
                "'[]' fixes no type of its own, and the other side gives it none — write one: 'let none: int[] = [];'");
            return;
        }
        if (l is PrimitiveType or ErrorType) return;

        var op = b.Operator is BinaryOp.Eq ? "==" : "!=";

        // NO unwrapping of '?T': comparing two optionals is not implemented in the backend, where
        // the verifier reports "equality comparison on type ?i64". The common case '?T == null' is
        // already handled above, and flow narrowing covers it too.
        if (l is Optional)
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(l)}' — an optional compares "
                + "against 'null'; narrow it first, then compare the value");
            return;
        }

        // A shape compares through the Equatable its block gives (05 §13 rule 6) — an array or a
        // view through std.core's, element by element; else it has no '=='.
        if ((IsShape(l) || l is CoroutineOf) && _equatable is { } shapeEquatable && Satisfies(l, shapeEquatable, SelfInstance(shapeEquatable, l)))
        {
            DesugarToMethodCall(b, "equals", scope);
            return;
        }

        if (CanConform(l))
        {
            if (_equatable is { } equatable && Satisfies(l, equatable, SelfInstance(equatable, l)))
            {
                // A failed check inside the call has reported already; no second message.
                DesugarToMethodCall(b, "equals", scope);
                return;
            }

            // A generic type that conforms under a bound ('extend<T :: [Equatable]> Handle<T>', which
            // ':: [Equatable]' on it writes): the argument that fails the bound is what is missing.
            if (_equatable is { } wanted && UnmetBound(l, wanted) is { } unmet)
            {
                _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                    $"'{op}' is not defined for '{TypeFacts.Display(l)}' — its equality needs '{TypeFacts.Display(unmet.Argument)}' "
                    + $"to be '{unmet.Bound.Name}', and it is not",
                    DiagnosticNote.Help($"declare '{TypeFacts.Display(unmet.Argument)}' with ':: [{unmet.Bound.Name}]'"));
                return;
            }

            DiagnosticNote[] identity = _identity is not null && TypeFacts.KindOf(l) == TypeSymbolKind.Class
                ? [DiagnosticNote.Help("where the question is whether it is the same object, declare the class with ':: [Identity]'")]
                : [];
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(l)}' — equality comes from "
                // a 'union' and a 'bits' declaration have no place for a list of interfaces
                + (TypeFacts.SymbolOf(l) is { } shared && (IsUnion(shared) || IsBits(shared))
                    ? $"'Equatable': write 'extend {shared.Name} :: [Equatable]' "
                    : "'Equatable': declare the type with ':: [Equatable]' ")
                + $"and a 'fn equals(o: {TypeFacts.Display(l)}): bool'", identity);
            return;
        }

        _de.Report("LYR-SEM0059", Severity.Error, b.Span,
            $"'{op}' is not defined for '{TypeFacts.Display(l)}'");
    }

    /// <summary>
    /// The first argument of a generic instance that a block conforming its type to
    /// <paramref name="iface"/> asks to conform to it as well, and does not — <c>Tex</c> for
    /// <c>Handle&lt;Tex&gt;</c> under <c>extend&lt;T :: [Equatable]&gt; Handle&lt;T&gt; :: [Equatable]</c>.
    /// <c>null</c> where no such block fails on a bound of that interface.
    /// </summary>
    private (LyrType Argument, TypeSymbol Bound)? UnmetBound(LyrType receiver, TypeSymbol iface)
    {
        if (receiver is not GenericInstance instance) return null;
        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, instance.Definition) || !CouldGive(block, iface)) continue;
            var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
            if (!TypeFacts.Match(BlockTargetType(block), receiver, map)) continue;
            foreach (var g in block.Generics)
            {
                if (!map.TryGetValue(g, out var bound)) continue;
                foreach (var c in g.Constraints)
                {
                    if (ConstraintInterface(c) is not { } named || !ReferenceEquals(named, iface)) continue;
                    if (!Satisfies(bound, named, Substitute(ResolveType(c, block.MethodScope), map))) return (bound, named);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// <c>x == null</c> where <c>x</c> can never be null (<c>LYR-SEM0059</c>, §6.2).
    ///
    /// <para>The lowering refused it as <c>LYR-ICE0002</c>, which says "this compiler version
    /// cannot lower it yet" about a program no version will ever run — §12.1 keeps that code for
    /// VALID Lyric. The pattern twin has been a sema error all along (<c>LYR-SEM0029</c>, a
    /// <c>null</c> pattern against a non-optional scrutinee); this is the expression side of the
    /// same sentence, and it now reaches <c>lyrc check</c> too.</para>
    ///
    /// <para>A BARE TYPE PARAMETER IS OPAQUE: no null operation on an
    /// expression of type <c>T</c> — not <c>== null</c>, not <c>??</c>, not <c>!</c>, not a
    /// <c>null</c> pattern — only on <c>?…</c>. A generic body is checked at its declaration, and
    /// there <c>T</c> is not an optional; that an instantiation may bind it to one changes
    /// nothing, because a generic <c>?T</c> at <c>T = ?int</c> is <c>??int</c>, and the body
    /// asks about ITS level. Lyric 4 exempted the type parameter here and in <c>??</c> while
    /// <c>!</c> and the pattern refused it — four ways of asking with two answers.</para>
    /// </summary>
    private void CheckNullTest(BinaryExpr b, LyrType l, LyrType r)
    {
        // Which side is the value: 'null == x' is the same test written round the other way.
        var value = l is NullType ? r : l;

        if (value is NullType or ErrorType or Optional) return;

        var op = b.Operator is BinaryOp.Eq ? "==" : "!=";
        if (value is TypeParamType parameter)
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{op} null' on '{parameter.Param.Name}' — a bare type parameter is opaque: whether it is "
                + $"absent is asked of a '?{parameter.Param.Name}'",
                DiagnosticNote.Help($"declare the value '?{parameter.Param.Name}' if it may be absent"));
            return;
        }
        _de.Report("LYR-SEM0059", Severity.Error, b.Span,
            $"'{op} null' on '{TypeFacts.Display(value)}' — a value of this type is never null",
            DiagnosticNote.Help($"declare it '?{TypeFacts.Display(value)}' if it may be absent"));
    }

    /// <summary>Can this type conform to an interface at all? Only what can carry a conformance
    /// list — directly or through an <c>extend</c> block.</summary>
    private static bool CanConform(LyrType t) => t switch
    {
        NamedRef { Symbol.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
            => true,
        GenericInstance { Definition.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
            => true,
        TypeParamType => true,
        StringViewType => true,
        _ => false,
    };

    /// <summary>
    /// Builds <c>left.method(right)</c>, checks it, and records it as what the operator means.
    ///
    /// <para>The synthetic nodes carry the operator expression's span, so anything reported or
    /// mapped from them lands on what the user wrote. They reuse the REAL operand nodes, which is
    /// what makes the lowering evaluate each operand exactly once. The operands were clean — poison
    /// returned before the operator was examined — so their second pass through the checker
    /// reproduces the same table entries.</para>
    /// </summary>
    private LyrType DesugarToMethodCall(BinaryExpr b, string method, SymbolTable scope,
        (LyrType Type, Symbol Symbol)? target = null, bool receiverTyped = false,
        IReadOnlyDictionary<GenericParamSymbol, LyrType>? openInBlock = null, LyrType? bound = null)
    {
        // MemberSpan stays invalid: this node is synthesized, the operator text carries no member
        // name an editor could point at or edit.
        var member = new MemberExpr(b.Left, method, IsOptional: false, b.Span)
            { MemberSpan = default };
        var call = new CallExpr(member, [b.Right], b.Span);
        if (target is { } t) _operatorTarget[member] = t;
        if (receiverTyped || TakesTheOtherSidesType(b.Left)) _typedReceiver.Add(member);

        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        if (bound is not null) _result.RecordConstraintInstance(member, bound);

        // What the operand bound of the block's own parameters, which no receiver binds.
        if (openInBlock is { Count: > 0 }) _result.SetOpenBlockArguments(call, openInBlock);
        _result.DesugarOperator(b, call);
        return type;
    }

    /// <summary>The type argument a call the compiler wrote is given instead of inferring it:
    /// '?int == ??int' is 'equalOptionals' at '?int', which the left side alone reads as 'int'.</summary>
    private readonly Dictionary<CallExpr, LyrType> _givenTypeArgument = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// An operator that IS a call of a <c>std.core</c> function: <c>equalOptionals(a, b)</c> for
    /// <c>?T == ?T</c>, <c>repeatArray(xs, n)</c> for <c>[x] * n</c> over objects. The name
    /// resolves as any callee does — the scope first, <c>std.core</c> unasked — and the call is
    /// checked like one written, so inference binds the function's <c>T</c> from the operands.
    /// </summary>
    private LyrType DesugarToFreeCall(Expr b, string function, SymbolTable scope, params Expr[] args) =>
        DesugarToFreeCall(b, function, scope, null, args);

    private LyrType DesugarToFreeCall(Expr b, string function, SymbolTable scope, LyrType? typeArgument,
        params Expr[] args)
    {
        var helper = new IdentifierExpr(function, b.Span);
        _compilerWritten.Add(helper); // std.core's helper, not a name of the program's that happens to match
        var call = new CallExpr(helper, args, b.Span);
        if (typeArgument is not null) _givenTypeArgument[call] = typeArgument;
        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        _result.DesugarOperator(b, call);
        return type;
    }

    /// <summary>Whether <c>==</c> or an ordering compares the two as views of bytes: a
    /// view on one side, a view or a string on the other — two strings keep their own.</summary>
    private static bool ComparesAsViews(LyrType l, LyrType r) =>
        (l is StringViewType || r is StringViewType)
        && l is StringViewType or PrimitiveType { Kind: PrimitiveKind.String }
        && r is StringViewType or PrimitiveType { Kind: PrimitiveKind.String };

    /// <summary>The value type of an equality between optionals: two
    /// optionals of one type, or an optional and a value of its type, which coerces up at the
    /// argument. <c>null</c> where this is no such equality.</summary>
    private static LyrType? OptionalEquality(LyrType l, LyrType r) =>
        l is Optional lo && (LyrType.Equal(l, r) || LyrType.Equal(lo.Inner, r)) ? lo.Inner
        : r is Optional ro && LyrType.Equal(ro.Inner, l) ? ro.Inner
        : null;

    /// <summary>
    /// <c>?T == ?T</c>: both absent, or both present and equal through the value's own equality
    /// — <c>std.core</c>'s <c>equalOptionals</c> under <c>T :: [Equatable]</c>, which the
    /// scalars satisfy through their conformances in <c>std.core</c>. No ordering on an optional.
    /// </summary>
    private void CheckOptionalEquality(BinaryExpr b, LyrType inner, SymbolTable scope)
    {
        if (inner is ErrorType) return;
        // A value that is a shape — an optional, a tuple, an array — carries the Equatable of
        // std.core's block on it (03 §3.4).
        var equatable = inner is PrimitiveType
            || ((CanConform(inner) || IsShape(inner)) && _equatable is { } eq && Satisfies(inner, eq, SelfInstance(eq, inner)));
        if (!equatable)
        {
            _de.Report("LYR-SEM0059", Severity.Error, b.Span,
                $"'{(b.Operator is BinaryOp.Eq ? "==" : "!=")}' is not defined for '?{TypeFacts.Display(inner)}' — two optionals "
                + $"compare through their values, and '{TypeFacts.Display(inner)}' carries no 'Equatable'");
            return;
        }
        DesugarToFreeCall(b, "equalOptionals", scope, inner, b.Left, b.Right);
    }

    /// <summary>Does a value of this type hold an object — a class, an array, a view, a closure,
    /// an interface value — directly or inside a struct, an enum payload, a tuple, an optional
    /// or an inline array? A string does not count: shared, nobody can tell. What <c>[x] * n</c>
    /// asks before it clones. A type parameter and an associated type count (03 §5.1): an
    /// instance may make them an object, and a generic body is checked once — counted as none, the
    /// instance over an object would be refused as a compiler bug.</summary>
    private bool HoldsReference(LyrType type) => type switch
    {
        ArrayOf or SliceOf or FnType or CoroutineOf => true,
        TypeParamType or AssocOf => true,
        Optional o => HoldsReference(o.Inner),
        InlineArrayOf ia => HoldsReference(ia.Element),
        TupleOf t => t.Elements.Any(HoldsReference),
        _ when TypeFacts.Is(type, TypeSymbolKind.Class) || TypeFacts.Is(type, TypeSymbolKind.Interface) => true,
        _ when TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } ts =>
            PayloadTypes(ts, type).Any(HoldsReference),
        _ => false,
    };

    /// <summary>The field types of a struct, or every payload type of an enum, in the instance's
    /// terms.</summary>
    private IEnumerable<LyrType> PayloadTypes(TypeSymbol ts, LyrType instance)
    {
        var subst = instance is GenericInstance gi ? SubstMap(gi) : EmptySubst;
        LyrType Of(LyrType t) => instance is GenericInstance ? Substitute(t, subst) : t;
        switch (ts.Declaration)
        {
            case StructDecl or ClassDecl:
                foreach (var fs in ts.Members.Symbols.OfType<FieldSymbol>()) yield return Of(FieldType(fs));
                break;
            case EnumDecl e:
                foreach (var v in e.Variants)
                {
                    foreach (var t in v.TupleFields ?? []) yield return Of(ResolveType(t, ts.Members));
                    foreach (var f in v.StructFields ?? []) yield return Of(ResolveType(f.Type, ts.Members));
                }
                break;
        }
    }

    /// <summary>
    /// What <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c> may compare beyond numerics:
    /// every type that conforms to <c>Ordered</c>.
    /// </summary>
    /// <remarks>
    /// <para>The desugar is <c>a.compare(b)</c>; which of the four operators stood there decides
    /// how the lowering reads the sign of the answer. One method, four operators — the reason
    /// <c>Ordered</c> has a single <c>compare</c> rather than four members.</para>
    ///
    /// <para><c>string</c> arrives here as a primitive and conforms through the stdlib's own
    /// <c>extend string :: [Ordered&lt;string&gt;]</c> — the same route any type takes, which is
    /// what finally admits <c>string &lt; string</c> without a rule of its own.</para>
    /// </remarks>
    private void CheckOrdered(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (!LyrType.Equal(l, r))
        {
            BadBinary(b, l, r);
            return;
        }

        if ((CanConform(l) || l is PrimitiveType)
            && _ordered is { } ordered
            && Satisfies(l, ordered, SelfInstance(ordered, l)))
        {
            DesugarToMethodCall(b, "compare", scope);
            return;
        }

        if (CanConform(l))
        {
            var op = b.Operator switch
            {
                BinaryOp.Lt => "<",
                BinaryOp.Le => "<=",
                BinaryOp.Gt => ">",
                _ => ">=",
            };
            _de.Report("LYR-SEM0003", Severity.Error, b.Span,
                $"'{op}' is not defined for '{TypeFacts.Display(l)}' — ordering comes from "
                + $"'Ordered': declare the type with ':: [Ordered]' and a "
                + $"'fn compare(o: {TypeFacts.Display(l)}): ?Ordering'");
            return;
        }

        BadBinary(b, l, r);
    }

    private LyrType CheckAdd(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (UnifyNumeric(b.Left, l, b.Right, r) is { } n) return n;
        if (TypeFacts.IsString(l) && TypeFacts.IsString(r)) return LyrType.String;      // "a" + "b"
        if (l is ArrayOf la && r is ArrayOf ra && LyrType.Equal(la.Element, ra.Element)) // [..] + [..]
            return new ArrayOf(la.Element);
        // A view and a view: a new array, through the block std.core gives
        // 'Slice<T>' — a shape's operator, as its '==' is (05 §13 rule 6).
        if (l is SliceOf ls && r is SliceOf rs && LyrType.Equal(ls.Element, rs.Element)
            && _add is { } add && Satisfies(l, add, new GenericInstance(add, [l])))
            return DesugarToMethodCall(b, "add", scope);
        return DesugarArithmetic(b, l, r, scope, _add, "add", "+") ?? BadBinary(b, l, r);
    }

    private LyrType CheckMul(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope)
    {
        if (UnifyNumeric(b.Left, l, b.Right, r) is { } n) return n;
        // "x" * 3 is std.core's repetition of a text, in the one order: '3 * "x"' is refused,
        // as 'n * [x]' is.
        if (TypeFacts.IsString(l) && TypeFacts.IsInteger(r))
            return DesugarToFreeCall(b, "repeatText", scope, b.Left, b.Right);
        // '[x] * n' repeats; 'n * [x]' does not — one order, as for a string.
        if (l is ArrayOf la && TypeFacts.IsInteger(r))
        {
            // An element that is or holds an object is CLONED into every slot (03 §5.1), never
            // shared: the array is built by std.core's 'repeatArray' under 'T :: [Clone]'. A
            // value element copies natively.
            if (!HoldsReference(la.Element)) return new ArrayOf(la.Element); // [0] * 5
            // A shape — 'int[]', '?C', a tuple — conforms through its block (05 §13.6): 'int[]' is
            // Clone since N2a, so '[[1, 2]] * 3' clones each row. A function value conforms to nothing.
            var cloneable = (la.Element is NamedRef or GenericInstance or TypeParamType || IsShape(la.Element) && la.Element is not FnType)
                && _clone is not null && Satisfies(la.Element, _clone, SelfInstance(_clone, la.Element));
            if (!cloneable)
                return Report(b.Span, "LYR-SEM0136",
                    $"'[x] * n' with an element of type '{TypeFacts.Display(la.Element)}', which "
                    + (MentionsTypeParam(la.Element) ? "an instance may make an object" : "is or holds an object")
                    + ", clones every slot — declare the element type with ':: [Clone]', or build "
                    + "the array with std.core's 'arrayOf(n, (i) => …)'",
                    scope.Lookup("arrayOf") is null ? CoreImport("arrayOf", Applicability.NeedsReview) : null);
            return DesugarToFreeCall(b, "repeatArray", scope, b.Left, b.Right);
        }
        return DesugarArithmetic(b, l, r, scope, _mul, "mul", "*") ?? BadBinary(b, l, r);
    }

    /// <summary>
    /// Arithmetic on a conforming type: <c>a + b</c> IS <c>a.add(b)</c>, under the rules of
    /// equality and ordering — conformance required, homogeneous operands, the call checked through
    /// the ordinary member path.
    /// </summary>
    /// <returns><c>null</c> when this is not a case for an interface at all, so the caller falls to
    /// its own rejection; a reported <see cref="ErrorType"/> when it is one and the conformance is
    /// missing.</returns>
    private LyrType? DesugarArithmetic(BinaryExpr b, LyrType l, LyrType r, SymbolTable scope,
        TypeSymbol? iface, string method, string opText)
    {
        if (iface is null) return null;
        // A scalar or a literal on the left of a type of the program's: the scalar's block answers.
        if (l is PrimitiveType scalar && r is NamedRef or GenericInstance && CanConform(r))
            return DesugarScalarLeft(b, scalar, r, scope, iface, method);
        if (!CanConform(l)) return null;

        // The conformance is picked by the RIGHT operand: 'Mul<float, Vec2>' is what 'v * 2.0'
        // asks for, and its SECOND argument is the result type. Homogeneous arithmetic is the
        // case where both arguments are the receiver's own type, and takes no separate rule.
        if (ArithmeticConformance(b, l, iface, r, method) is { } chosen)
            return DesugarToMethodCall(b, method, scope, (chosen.Type, chosen.Implementation),
                openInBlock: chosen.Open, bound: chosen.Bound);

        var lt = TypeFacts.Display(l);
        var rt = TypeFacts.Display(r);
        var conformance = LyrType.Equal(l, r) ? iface.Name : $"{iface.Name}<{rt}>";
        _de.Report("LYR-SEM0003", Severity.Error, b.Span,
            $"'{opText}' is not defined for '{lt}' and '{rt}' — it comes from '{iface.Name}': "
            + $"declare the type with ':: [{conformance}]' and a "
            + $"'fn {method}(rhs: {rt}): {lt}'"
            + (LyrType.Equal(l, r) ? "" : $", or write the operand as a '{lt}'"));
        return LyrType.Error;
    }

    /// <summary>
    /// <c>s + v</c> with a scalar <c>s</c> and a type of the program's <c>v</c>: the conformance of the
    /// scalar, <c>extend float32 :: [Add&lt;W&lt;float32&gt;&gt;]</c>, picked by the right operand as every
    /// conformance is. The scalar's own type wins; a literal that has no block of its own type adapts
    /// to the one other scalar that has one, and is ambiguous where two have.
    /// </summary>
    /// <returns><c>null</c> where no scalar takes part, so the caller refuses it as before.</returns>
    private LyrType? DesugarScalarLeft(BinaryExpr b, PrimitiveType left, LyrType right, SymbolTable scope,
        TypeSymbol iface, string method)
    {
        List<ArithmeticCandidate> Taking(PrimitiveType scalar) =>
            ArithmeticCandidates(scalar, iface, method, right).Where(c => LyrType.Equal(c.Operand, right)).ToList();

        var chosen = Taking(left);
        var type = left;
        if (chosen.Count == 0)
        {
            var fitting = new List<(PrimitiveType Type, List<ArithmeticCandidate> Taking)>();
            foreach (var kind in Enum.GetValues<PrimitiveKind>())
            {
                var other = new PrimitiveType(kind);
                if (kind == left.Kind || !LiteralAdaptsTo(b.Left, other)) continue;
                if (Taking(other) is { Count: > 0 } found) fitting.Add((other, found));
            }
            if (fitting.Count == 0) return null;
            if (fitting.Count > 1)
            {
                _de.Report("LYR-SEM0083", Severity.Error, b.Span,
                    $"the literal fits more than one scalar with '{iface.Name}<{TypeFacts.Display(right)}>' — "
                    + string.Join(" and ", fitting.Select(f => $"'{TypeFacts.Display(f.Type)}'"))
                    + " — give it a type");
                return LyrType.Error;
            }
            (type, chosen) = fitting[0];
            AdaptLiteralType(b.Left, type);
        }

        if (chosen.Select(c => c.Implementation).Distinct().Count() > 1)
        {
            _de.Report("LYR-SEM0083", Severity.Error, b.Span,
                $"'{TypeFacts.Display(type)}' conforms to '{iface.Name}' with '{TypeFacts.Display(right)}' "
                + "more than once, and the two do not agree on what to call — one of them has to go");
            return LyrType.Error;
        }
        return DesugarToMethodCall(b, method, scope, (chosen[0].Type, chosen[0].Implementation),
            receiverTyped: !ReferenceEquals(type, left), openInBlock: chosen[0].Open);
    }

    /// <summary>
    /// The implementation behind <c>a op b</c>: the conformance of <c>a</c>'s type to
    /// <paramref name="iface"/> whose first argument is <c>b</c>'s type, and the method the site
    /// that declared it provides.
    ///
    /// <para>Resolved HERE rather than by the member lookup because the name does not decide: two
    /// conformances contribute two <c>mul</c>, and only the operand type tells them apart. What
    /// comes back is bound to the synthetic member node, so the call — and the lowering after it
    /// — sees one target and no ambiguity.</para>
    /// </summary>
    /// <returns><c>null</c> when no conformance matches; the caller reports.</returns>
    private ArithmeticCandidate? ArithmeticConformance(
        BinaryExpr b, LyrType receiver, TypeSymbol iface, LyrType argument, string method)
    {
        var candidates = ArithmeticCandidates(receiver, iface, method, argument).ToList();

        // The written type first, an ADAPTED literal second. Two passes rather than one rule,
        // because an exact conformance has to win: a type carrying both 'Mul<int, T>' and
        // 'Mul<float, T>' multiplies by '2' through the int one, and the float one would be just
        // as reachable if a single pass took whatever matched first.
        if (Pick(candidates.Where(c => LyrType.Equal(c.Operand, argument))) is { } exact)
            return exact;

        var adapting = candidates
            .Where(c => c.Operand is PrimitiveType prim && LiteralAdaptsTo(b.Right, prim))
            .ToList();
        if (Pick(adapting) is not { } fitted) return null;

        AdaptLiteralType(b.Right, (PrimitiveType)adapting[0].Operand);
        return fitted;

        ArithmeticCandidate? Pick(IEnumerable<ArithmeticCandidate> matching)
        {
            ArithmeticCandidate? found = null;
            var ambiguous = false;
            foreach (var c in matching)
            {
                if (found is null) found = c;
                else if (!ReferenceEquals(found.Value.Implementation, c.Implementation)) ambiguous = true;
            }

            // Two conformances agreeing on the operand and differing in what they call: '*' would
            // have two meanings on one pair of types, and nothing in the expression says which.
            // Refused rather than resolved by declaration order, which is not a rule anybody
            // could rely on.
            if (ambiguous)
                _de.Report("LYR-SEM0083", Severity.Error, b.Span,
                    $"'{TypeFacts.Display(receiver)}' conforms to '{iface.Name}' with "
                    + $"'{TypeFacts.Display(argument)}' more than once, and the two do not agree "
                    + "on what to call — one of them has to go");
            return found;
        }
    }

    /// <summary>One way to satisfy <c>a op b</c>: what the conformance takes on the right, and the
    /// function that serves it with its type in the receiver's terms.</summary>
    private readonly record struct ArithmeticCandidate(
        LyrType Operand, LyrType Type, FunctionSymbol Implementation,
        IReadOnlyDictionary<GenericParamSymbol, LyrType>? Open = null, LyrType? Bound = null);

    /// <summary>Everything the receiver's type could multiply (add, …) with, one entry per
    /// conformance to <paramref name="iface"/>.</summary>
    private IEnumerable<ArithmeticCandidate> ArithmeticCandidates(
        LyrType receiver, TypeSymbol iface, string method, LyrType right)
    {
        // A TYPE PARAMETER carries its conformance in a constraint, and there is no implementation
        // to point at: the call goes to the interface member and monomorphization fills it in per
        // instantiation. Which constraint, though, is the same question — 'T :: [Mul<float, T>]'
        // and 'T :: [Mul<T, T>]' both provide 'mul', and the operand tells them apart.
        if (receiver is TypeParamType tp)
        {
            foreach (var constraint in tp.Param.Constraints)
            {
                if (constraint is not NamedType nt) continue;
                foreach (var (it, subst) in ClosureOfNode(nt))
                {
                    if (!ReferenceEquals(it, iface) || it.Generics.Length is not (1 or 2)) continue;
                    if (!subst.TryGetValue(it.Generics[0], out var operand)) continue;
                    if (it.Members.LookupLocal(method) is not FunctionSymbol member) continue;
                    // 'Self' in the constraint is the parameter; the 5 shape's 'Out'
                    // stays 'T.Out' until the constraint fixes it ('Add<Out = T>').
                    var withSelf = WithSelf(subst, it, receiver);
                    var signature = Substitute(FnTypeOf(member), withSelf);
                    if (FixationsOf(nt, tp.Param) is { Length: > 0 } fixations)
                        signature = ApplyFixations(signature, tp.Param, fixations);
                    // Which bound's: two of one interface answer one member name.
                    yield return new ArithmeticCandidate(Substitute(operand, withSelf), signature, member,
                        Bound: new GenericInstance(it, it.Generics.Select(g => subst.TryGetValue(g, out var a)
                            ? Substitute(a, withSelf) : new TypeParamType(g)).ToArray()));
                }
            }
            yield break;
        }

        // A scalar's conformances stand in blocks on the built-in.
        var builtin = receiver as PrimitiveType;
        if ((builtin is null ? TypeSymbolOf(receiver) : BuiltinSymbol(builtin)) is not { } ts) yield break;
        var ofInstance = receiver is GenericInstance gi ? SubstMap(gi) : EmptySubst;

        foreach (var (instance, site, bound) in ConformancesTo(ts, iface, ofInstance, builtin, right))
        {
            // 'Add<Rhs = Self>' with its 'Out' answer: the one argument is the operand. Another
            // shape is a stdlib mismatch, not a program error; it matches nothing.
            if (instance is not GenericInstance { Arguments.Length: 1 } inst) continue;
            var operandType = Substitute(Substitute(inst.Arguments[0], SelfMap(iface, receiver)), bound);
            if (ImplementationOf(ts, site, method, operandType, ofInstance) is not { } impl)
                continue;

            // A generic block's method is written in the block's own parameters, which the
            // receiver binds: 'extend<T> W<T> :: [Add<T>]' answers a 'W<float32>' here, no 'W<T>'.
            var served = site is null && _comp.Extensions.BlockOf(impl) is { Generics.Length: > 0 } own
                && BlockSubstitution(own, receiver) is { } ownBound ? Merge(bound, ownBound) : bound;
            var block = site ?? _comp.Extensions.BlockOf(impl);
            var open = block is { Generics.Length: > 0 }
                ? OpenParametersOf(block).Where(served.ContainsKey).ToDictionary<GenericParamSymbol, GenericParamSymbol, LyrType>(
                    p => p, p => served[p], ReferenceEqualityComparer.Instance)
                : null;
            yield return new ArithmeticCandidate(
                operandType, Substitute(FnTypeOf(impl), served), impl, open);
        }
    }

    /// <summary>Every conformance of a type to ONE interface, with the site that declared it:
    /// <c>null</c> for the type's own <c>::</c> list, otherwise the <c>extend</c> block.
    ///
    /// <para>Unlike <see cref="InterfacesOf"/> this does NOT deduplicate by instance — the whole
    /// point is that a type may name the same interface twice with different arguments.</para>
    /// </summary>
    private IEnumerable<(LyrType Instance, ExtensionBlock? Site, Dictionary<GenericParamSymbol, LyrType> Bound)> ConformancesTo(
        TypeSymbol ts, TypeSymbol iface, Dictionary<GenericParamSymbol, LyrType> ofInstance, LyrType? builtin = null,
        LyrType? operand = null)
    {
        foreach (var node in DeclaredInterfaceNodes(ts))
            foreach (var instance in InstancesOfNode(node, ts, iface, ofInstance))
                yield return (instance, null, ofInstance);

        foreach (var block in _comp.Extensions.Blocks)
        {
            if (!ReferenceEquals(block.Target, ts)) continue;
            if (!Reaches(block)) continue;
            var map = ofInstance;
            if (block.Generics.Length > 0)
            {
                // A parameter only the conformance names is bound by the right operand, as a
                // constraint's instance binds it (05 §13 rule 9).
                var asked = operand is null ? null : new GenericInstance(iface, [operand]);
                if (BlockSubstitution(block, builtin ?? Substitute(SelfType(ts), ofInstance), asked) is not { } blockMap) continue;
                map = Merge(ofInstance, blockMap);
            }
            foreach (var node in block.Decl.Interfaces)
                foreach (var instance in InstancesOfNode(node, ts, iface, map))
                    yield return (instance, block, map);
        }
    }

    // What one conformance node contributes for 'iface' — itself when it names it, and every
    // parent that reaches it — in the conforming type's terms.
    private IEnumerable<LyrType> InstancesOfNode(TypeNode node, TypeSymbol ts, TypeSymbol iface,
        Dictionary<GenericParamSymbol, LyrType> ofInstance)
    {
        if (Conformance.InterfaceOf(node, _binding) is not { } direct) yield break;
        foreach (var (p, instance) in InterfaceClosure(direct, ResolveType(node, DeclarationScope(ts))))
            if (ReferenceEquals(p, iface))
                yield return Substitute(instance, ofInstance);
    }

    /// <summary>The method one conformance site provides: the block's own, or — for a conformance
    /// in the type's own list — its member, else a visible extension method that fits the
    /// operand.</summary>
    private FunctionSymbol? ImplementationOf(TypeSymbol ts, ExtensionBlock? site, string method,
        LyrType parameter, Dictionary<GenericParamSymbol, LyrType> ofInstance)
    {
        if (site is not null) return site.MethodScope.LookupLocal(method) as FunctionSymbol;
        if (ts.Members.LookupLocal(method) is FunctionSymbol own)
        {
            // Two conformances in the type's own list are two methods of the name: the operand
            // says which, as between two blocks.
            foreach (var candidate in ts.Members.OverloadsLocal(method))
                if (candidate is FunctionSymbol overload
                    && Substitute(FnTypeOf(overload), ofInstance) is FnType { Parameters.Length: 1 } taken
                    && LyrType.Equal(taken.Parameters[0], parameter))
                    return overload;
            return own;
        }

        // The conformance stands on the type, the implementation in an extension — allowed since
        // extensions exist. With several of them the parameter type decides, which is the same
        // question the conformance check answers with SEM0042.
        foreach (var ext in _comp.Extensions.MethodsFor(ts))
        {
            if (ext.Symbol.Name != method) continue;
            if (!Reaches(ext)) continue;
            if (Substitute(FnTypeOf(ext.Symbol), ofInstance) is FnType { Parameters.Length: 1 } fn
                && LyrType.Equal(fn.Parameters[0], parameter))
                return ext.Symbol;
        }
        return null;
    }

    /// <summary>The declaring symbol behind a conforming type, for the two forms that carry a
    /// conformance list of their own.</summary>
    private static TypeSymbol? TypeSymbolOf(LyrType t) => t switch
    {
        NamedRef nr => nr.Symbol,
        GenericInstance gi => gi.Definition,
        _ => null,
    };

    /// <summary>
    /// Gives an EMPTY array literal its element type from the context.
    /// </summary>
    /// <remarks>
    /// <para><c>[]</c> has no element type of its own; it comes from outside. Where the expected type
    /// is already at hand while checking (<c>let xs: int[] = []</c>), the ordinary context passing
    /// does it; where it is not, it has to be supplied afterwards.</para>
    /// <para>There are two such places: arguments, where the two-phase inference types non-lambda
    /// arguments without context, and <c>??</c>, where only <see cref="IsAssignable"/> is asked
    /// rather than <see cref="CheckAssignable"/>.</para>
    /// <para>The call has to come BEFORE any poison check: the type of the empty literal contains an
    /// <c>ErrorType</c>, but it is not a reported error — it is an open slot the context is about to
    /// close.</para>
    /// </remarks>
    private bool AdaptEmptyArray(Expr expr, LyrType to)
    {
        while (to is Optional optional) to = optional.Inner;

        if (expr is not ArrayLitExpr { Elements.Length: 0 }) return false;
        // A view takes the array of its element type, which stands as a view of itself (03 §5.2
        // rule 4): 'take([])' with 'take(s: Slice<uint8>)'.
        LyrType? array = to switch { ArrayOf => to, SliceOf view => new ArrayOf(view.Element), _ => null };
        if (array is null) return false;

        _result.SetType(expr, array);
        return true;
    }

    private LyrType CheckCoalesce(BinaryExpr b, LyrType l, LyrType r)
    {
        if (l is Optional o)
        {
            // Adapt first, then ask: 'source() ?? []' would otherwise fail on an '<error>[]' on the
            // right, although the target type stands next to it.
            if (AdaptEmptyArray(b.Right, o.Inner)) return o.Inner;

            // ?T ?? T yields T; a literal on the right is a T (03 §1.3), and noted as one — or
            // the lowering stores an 'int' constant where the 'uint8' goes.
            if (IsAssignable(b.Right, r, o.Inner))
            {
                AdaptLiteralType(b.Right, o.Inner);
                return o.Inner;
            }
            if (IsAssignable(b.Right, r, l)) return l;              // ?T ?? ?T yields ?T
            BadBinary(b, l, r);
            return o.Inner;
        }
        if (l is NullType) return r; // null ?? b yields the type of b

        // AN OPTIONAL-ONLY OPERATOR ON SOMETHING THAT IS NEVER NULL. This used to read "no effect,
        // but no type error" and leave the refusal to the lowering, as LYR-ICE0002 — a code §12.1
        // keeps for VALID Lyric, carrying the note "this compiler version cannot lower it yet"
        // about a program no version will ever run. The force-unwrap beside it has been
        // LYR-SEM0005 all along; this is the same rule and now the same code, in the phase that
        // knows the types. 'lyrc check' sees it too, which it did not before.
        //
        // A bare type parameter is opaque, as CheckNullTest says: '??' is asked of a
        // '?T', never of a 'T' that an instantiation might happen to make optional.
        if (l is not ErrorType)
            _de.Report("LYR-SEM0005", Severity.Error, b.Span,
                l is TypeParamType
                    ? $"'??' on '{TypeFacts.Display(l)}' — a bare type parameter is opaque; '??' is asked of a '?{TypeFacts.Display(l)}'"
                    : $"'??' on '{TypeFacts.Display(l)}' — a value of this type is never null, so the "
                      + "right side can never be reached");

        return l;
    }

    private LyrType CheckAssign(AssignExpr a, SymbolTable scope)
    {
        // a plain '=' writes what the target names and reads nothing of it
        if (a.Operator is null)
            for (var part = a.Target; ; )
            {
                _written.Add(part);
                if (part is MemberExpr m) part = m.Target;
                else if (part is IndexExpr ix) part = ix.Target;
                else break;
            }
        CheckExpr(a.Target, scope); // binds RefOf
        if (a.Operator is null && a.Target is MemberExpr into && BitsFieldAt(into) is { } bitsField)
            CheckBitsValue(bitsField, a.Value);
        // A string's characters are read and not written: the string is immutable, and a
        // view of it reads.
        if (a.Target is IndexExpr { Index: not SliceRangeExpr } ofText
            && _result.TypeOf(ofText.Target) is StringViewType or PrimitiveType { Kind: PrimitiveKind.String })
            return Report(a.Span, "LYR-SEM0019",
                $"'{TypeFacts.Display(_result.TypeOf(ofText.Target)!)}' is read by index and not written — "
                + "a string is immutable, and a view of it reads");
        // 'x[k] = v' on a type's own index writes 'x.setIndex(k, v)', and a compound
        // 'x[k] op= v' reads and writes it with 'x' and 'k' evaluated ONCE, as on an array's element: the lowering holds the two, and what is
        // stored here is the write — its value argument the operation, a node of its own.
        if (a.Target is IndexExpr { Index: not SliceRangeExpr } written && _coreIndex is { } readIndex
            && _result.TypeOf(written.Target) is var holder && IndexesThrough(holder, readIndex))
        {
            if (NotWrittenByIndex(holder) is { } readOnly) return Report(a.Span, "LYR-SEM0019", readOnly);
            var element = _result.TypeOf(written) ?? LyrType.Error;
            if (element.IsError) return LyrType.Error;

            if (a.Operator is { } compound
                and not (BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce))
            {
                // What 'x[k] op v' says, 'x[k] op= v' says: the operation is checked as the one
                // written, its left side the target — typed where it stands, and not again.
                var operation = new BinaryExpr(written, compound, a.Value, a.Span);
                var outer = _typedTarget;
                LyrType computed;
                _typedTarget = written;
                try { computed = CheckExpr(operation, scope); }
                finally { _typedTarget = outer; }
                if (computed.IsError) return LyrType.Error;

                if (!IsAssignable(a.Value, computed, element))
                {
                    CheckAssignable(a.Value, computed, element, a.Span);
                    return LyrType.Error;
                }

                _typedTarget = operation;
                try { DesugarIndex(written, a, "setIndex", [KeyOf(written), operation], scope); }
                finally { _typedTarget = outer; }
                return element;
            }

            // '??=' carries the rule of '??', as on a variable (below).
            if (a.Operator is BinaryOp.Coalesce && element is not (Optional or NullType))
                return Report(a.Span, "LYR-SEM0005",
                    $"'??=' on '{TypeFacts.Display(element)}' — a value of this type is never null, so the "
                    + "assignment can never happen");
            DesugarIndex(written, a, "setIndex", [KeyOf(written), a.Value], scope);
            return element;
        }
        var targetSym = a.Target switch
        {
            IdentifierExpr => _result.RefOf(a.Target),
            MemberExpr m => ModuleGlobalOf(m),
            _ => null,
        };
        // The binding holds another iterator from here on: a loop that walked the old one says
        // nothing about the next (07 §2 rule 4).
        if (targetSym is not null)
            foreach (var frame in _walked) frame.Remove(targetSym);
        // For identifier targets take the DECLARED type rather than the narrowed one, or 'x = null' on
        // a narrowed ?T would wrongly be an error.
        var targetType = targetSym is not null ? DeclaredType(targetSym) ?? _result.TypeOf(a.Target) : _result.TypeOf(a.Target);

        // A compound assignment is the operator it carries: whatever 'a = a + b' says, 'a += b'
        // says too. Checked by synthesizing the binary and running it through CheckBinary — the
        // SAME rules as the written form, not a second copy of them.
        //
        // Until this check, the only rule on a compound was that the right operand be assignable to
        // the left, which holds for any value of the target's own type. 'p += p' on a struct passed
        // the checker and the lowering emitted an integer add over two references — the 's += "x"'
        // bug of v1.1.0, one type over, invisible in a release build where the verifier does not
        // run.
        //
        // The short-circuit and coalesce forms keep the old path: their meaning is not "apply the
        // operator to both sides" — '??=' assigns only when the target is null — and running the
        // left side through CheckBinary would apply narrowing rules meant for expressions.
        LyrType value;
        if (a.Operator is { } op
            and not (BinaryOp.LogicalAnd or BinaryOp.LogicalOr or BinaryOp.Coalesce))
        {
            var binary = new BinaryExpr(a.Target, op, a.Value, a.Span);
            var outerTarget = _typedTarget;
            _typedTarget = a.Target;
            try { value = CheckBinary(binary, scope); }
            finally { _typedTarget = outerTarget; }

            // The binary desugars through an operator interface: store the call ON THE ASSIGN,
            // where the lowering finds it. The call's receiver is the target node, for which the
            // lowering puts the value it has read — so what leads to the place is evaluated once
            // (08 §3 rule 2), a field and an element as a variable.
            if (_result.OperatorCallOf(binary) is { } operatorCall)
                _result.DesugarOperator(a, operatorCall);
        }
        else
        {
            value = CheckExpr(a.Value, scope, targetType);

            // '??=' carries the rule of the '??' it is named after: a target that can never be
            // null can never take the right side. Same code, same reason — see CheckCoalesce.
            if (a.Operator is BinaryOp.Coalesce
                && targetType is not (ErrorType or Optional or NullType))
                _de.Report("LYR-SEM0005", Severity.Error, a.Span,
                    targetType is TypeParamType
                        ? $"'??=' on '{TypeFacts.Display(targetType)}' — a bare type parameter is opaque; "
                          + $"'??=' is asked of a '?{TypeFacts.Display(targetType)}'"
                        : $"'??=' on '{TypeFacts.Display(targetType)}' — a value of this type is never "
                          + "null, so the assignment can never happen");
        }

        // The lvalue and mutability check happens in SemaRules; only type compatibility here.
        // a local whose writing view was inferred, taking one that only reads: SemaRules says it,
        // where every use of the local is known
        if (!(a.Operator is null && targetSym is LocalSymbol { Declaration: BindingStmt { Type: null } }
              && targetType is SliceOf { ReadOnly: false } && value is SliceOf { ReadOnly: true }
              && LyrType.Equal(value, targetType) && _comp.HoldsBorrowsIn(a.Span.File)))
            CheckAssignable(a.Value, value, targetType, a.Span);
        if (targetSym is not null) _narrowed.Remove(targetSym); // a reassignment drops the narrowing
        if (a.Operator is null or BinaryOp.Coalesce && a.Target is MemberExpr bit && BitsFieldAt(bit) is { } written2)
            RefuseNullInBits(written2, a.Value, value);
        return targetType;
    }

    private GlobalSymbol? ModuleGlobalOf(MemberExpr m)
    {
        var holder = _result.RefOf(m.Target);
        if (holder is ImportBindingSymbol { Target: var imported }) holder = imported;
        if (holder is not ModuleSymbol) return null;
        var member = _result.RefOf(m);
        if (member is ImportBindingSymbol { Target: var importedMember }) member = importedMember;
        return member as GlobalSymbol;
    }

    private static string OperatorText(BinaryOp op) => op switch
    {
        BinaryOp.Add => "+",
        BinaryOp.Sub => "-",
        BinaryOp.Mul => "*",
        BinaryOp.Div => "/",
        BinaryOp.Rem => "%",
        BinaryOp.BitAnd => "&",
        BinaryOp.BitOr => "|",
        BinaryOp.BitXor => "^",
        BinaryOp.Shl => "<<",
        BinaryOp.Shr => ">>",
        BinaryOp.AddWrap => "+%",
        BinaryOp.SubWrap => "-%",
        BinaryOp.MulWrap => "*%",
        BinaryOp.Lt => "<",
        BinaryOp.Le => "<=",
        BinaryOp.Gt => ">",
        BinaryOp.Ge => ">=",
        BinaryOp.Eq => "==",
        BinaryOp.Ne => "!=",
        BinaryOp.In => "in",
        BinaryOp.NotIn => "!in",
        BinaryOp.LogicalAnd => "&&",
        BinaryOp.LogicalOr => "||",
        BinaryOp.Coalesce => "??",
        _ => op.ToString(),
    };

    private static LyrType? DeclaredType(Symbol s) => s switch
    {
        LocalSymbol l => l.Type,
        ParameterSymbol p => p.Type,
        _ => null
    };

    /// <summary>
    /// <c>a..b</c>, which is a loop head and not a value.
    ///
    /// <para>The grammar has no range expression — <c>RangePattern</c> in a <c>match</c> and the
    /// iterable of a <c>for-in</c> are the two places <c>..</c> occurs — and
    /// <see cref="RangeOf"/> says of itself that it is the internal type of <c>0..9</c> and not a
    /// spec type. Nothing lowers it, so a range that escapes into a value position reached the
    /// backend and crashed there: <c>let r = 1..5;</c> and <c>[1..3]</c> both did, because an
    /// INFERRED type is the one case nothing checks it against. Where a type is written down the
    /// assignment already refused it.</para>
    ///
    /// <para>Refused here rather than turned into a lowering limit, because it is a rule and not a
    /// gap: a range has no representation to give it, and giving it one would be a language
    /// decision.</para>
    /// </summary>
    private LyrType CheckRange(RangeExpr r, SymbolTable scope)
    {
        var lo = CheckExpr(r.Low, scope);
        var hi = CheckExpr(r.High, scope);
        // Two characters bound a range of characters: 'c in 'a'..='z'', and
        // walked it gives the scalar values between, the surrogates passed over (std.core).
        var chars = TypeFacts.IsChar(lo) && TypeFacts.IsChar(hi);
        var elem = chars ? lo : UnifyNumeric(r.Low, lo, r.High, hi);
        if (elem is null && !lo.IsError && !hi.IsError)
            _de.Report("LYR-SEM0003", Severity.Error, r.Span, $"range bounds must be matching numerics or two characters, got '{TypeFacts.Display(lo)}' and '{TypeFacts.Display(hi)}'");

        // In a 'for' head the range is the counted loop and no value; everywhere
        // else 'a..b' is a 'Range<T>' and 'a..=b' a 'RangeInclusive<T>' of std.core, holding its
        // bounds. Lyric 4 refused the value. A range of characters is the value in a head too: its
        // walk passes over the surrogates, which a counted loop would count.
        if (ReferenceEquals(r, _rangeInPosition) && !chars) return new RangeOf(elem ?? LyrType.Error);
        if (elem is null || elem.IsError) return LyrType.Error;
        var symbol = r.IsInclusive ? _rangeInclusive : _range;
        if (symbol is null)
            return Report(r.Span, "LYR-SEM0090", "a range value needs 'Range' of std.core, which is not loaded");
        return new GenericInstance(symbol, [elem]);
    }

}
