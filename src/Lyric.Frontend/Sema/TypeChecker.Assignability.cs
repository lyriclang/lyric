using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    // --- arithmetic, assignability, literal fit ---

    /// <summary>
    /// Brings two numeric operands to one type; an untyped literal adapts to the other.
    /// </summary>
    /// <remarks>
    /// <para>The adaptation is RECORDED here, not only checked. With <c>LiteralAdaptsTo</c> alone the
    /// sema accepts <c>a + 1</c> with <c>a: int8</c> but still notes <c>int</c> for the <c>1</c>, and
    /// the lowering puts a <c>const i64</c> next to an i8 operand — a compiler crash in the IR
    /// verifier with "operand types differ".</para>
    /// <para><see cref="AdaptLiteralType"/> describes the same error for the assignment path.</para>
    /// </remarks>
    private LyrType? UnifyNumeric(Expr le, LyrType l, Expr re, LyrType r)
    {
        if (LyrType.Equal(l, r) && TypeFacts.IsNumeric(l)) return l;

        if (TypeFacts.IsNumeric(l) && l is PrimitiveType pl && LiteralAdaptsTo(re, pl))
        {
            AdaptLiteralType(re, pl);   // r adapts to l
            return l;
        }

        if (TypeFacts.IsNumeric(r) && r is PrimitiveType pr && LiteralAdaptsTo(le, pr))
        {
            AdaptLiteralType(le, pr);   // l adapts to r
            return r;
        }

        return null;
    }

    /// <summary>A binding with a written type, <c>let x: int = "three"</c>: in Lyric 5 the mismatch
    /// is the initializer's, and the written type carries the label — "expected 'int' here".</summary>
    private void CheckBindingAssignable(Expr initializer, LyrType from, LyrType to, Span statement, TypeNode? written)
    {
        if (written is null) { CheckAssignable(initializer, from, to, statement); return; }
        _expectedAt = written.Span;
        try { CheckAssignable(initializer, from, to, initializer.Span); }
        finally { _expectedAt = null; }
    }

    /// <summary>Where the type a mismatch is measured against is written, while a binding is checked.</summary>
    private Span? _expectedAt;

    private void CheckAssignable(Expr expr, LyrType from, LyrType to, Span span,
        string? paramName = null, Span? paramSpan = null)
    {
        // An optional of an interface made here is made the way the interface is, the value
        // lifted and then wrapped: '?Greeter' from a 'Cat' asks what 'Greeter' from a 'Cat'
        // asks. 'null' makes no value of it, and an optional source is not wrapped here — '?Dog'
        // to '?Walker' is no conversion at all.
        var liftedTo = to;
        while (liftedTo is Optional { Inner: var inner } && from is not (NullType or Optional))
            liftedTo = inner;
        // A value of an interface arises here: an interface a table cannot serve — a
        // member naming 'Self' beyond the receiver, a static, a generic one — is a constraint
        // and no type for a value; said where the value would come to be.
        if (TypeFacts.KindOf(liftedTo) == TypeSymbolKind.Interface && !LyrType.Equal(from, liftedTo) && !from.IsError
            && TypeFacts.SymbolOf(liftedTo) is { } boxedInto && !ValueUsable(boxedInto, out var why, liftedTo))
        {
            _de.Report("LYR-SEM0126", Severity.Error, span,
                $"'{boxedInto.Name}' is usable as a constraint only, not as the type of a value — {why}; "
                + $"write 'fn f<T :: [{boxedInto.Name}]>(…)'");
            return;
        }
        // A value of an interface through a shape's block or a blanket conformance (05 §13
        // rules 6, 8) is made — the shape in a box, the type with the block's row.
        if (AdaptEmptyArray(expr, to)) return;

        // An error INSIDE one of the types means the cause is already reported, by the poison rule.
        // Testing only whether the type ITSELF is an ErrorType lets a 'fn(int) -> <error>' through and
        // produces "cannot assign 'fn(int) -> <error>' to 'fn(int) -> U'", which says nothing to the
        // reader and buries the actual message next to it.
        if (ContainsError(from) || ContainsError(to)) return;

        if (!IsAssignable(expr, from, to))
        {
            var fromText = TypeFacts.Display(from);
            var toText = TypeFacts.Display(to);
            // "cannot assign 'T' to 'T'" explains nothing. When the DISPLAY collides the types
            // differ by identity: two declarations sharing a name, or a generic reaching
            // itself at a larger type — which monomorphization refuses (§8.1).
            var hint = fromText == toText
                ? " — two different types share this name (declared in different scopes, or a "
                  + "generic call instantiating itself at a larger type, which cannot be "
                  + "monomorphized)"
                : FixationMismatch(from, to) is { } differs ? $" — {differs}"
                : to is FnType { IsC: true } && from is FnType { IsC: false }
                    ? " — C calls a function by its address alone: a function by its name, or a lambda that captures "
                      + "nothing and throws nothing, of the same signature"
                : "";
            DiagnosticNote[] notes = [.. ConversionHelp(expr, from, to, fromText, toText), .. FieldBehindMethod(expr)];
            var labels = paramSpan is { File.IsValid: true } ps && paramName is not null
                ? new[] { new LabeledSpan(ps, $"parameter '{paramName}' expects '{toText}' here") }
                : _expectedAt is { File.IsValid: true } at
                    ? new[] { new LabeledSpan(at, $"expected '{toText}' here") }
                    : null;
            _de.Report(new Diagnostic("LYR-SEM0001", Severity.Error, span, $"cannot assign '{fromText}' to '{toText}'{hint}", notes)
            {
                PrimaryLabel = paramName is not null ? $"expected '{toText}' for parameter '{paramName}'" : null,
                Labels = labels,
            });
            return;
        }

        AdaptLiteralType(expr, to);
    }

    private DiagnosticNote[] ConversionHelp(Expr expr, LyrType from, LyrType to, string fromText, string toText)
    {
        if (from is Optional { Inner: var inner } && (LyrType.Equal(inner, to) || IsAssignable(expr, inner, to)))
            return [DiagnosticNote.Help($"unwrap '{fromText}' with '?? <default>' or narrow with 'if (let v = ...)'")];
        if (to is PrimitiveType { Kind: PrimitiveKind.String })
        {
            if (from is PrimitiveType { Kind: not (PrimitiveKind.String or PrimitiveKind.Void) })
                return [DiagnosticNote.Help($"convert '{fromText}' to 'string' with '.show()' or string interpolation 'f\"{{...}}\"'")];
            if (from is StringViewType)
                return [Written("convert 'StringView' to 'string' with '.toString()'", expr, ".toString()")];
        }
        if (to is ArrayOf array && from is SliceOf or InlineArrayOf && CopiedElement(from) is { } element
            && LyrType.Equal(element, array.Element))
        {
            var copy = CopySuffix(from);
            return [Written($"copy into a heap array with '{copy}'", expr, copy)];
        }
        // 'b - a' as a comparison: the sign says in other languages what an 'Ordering' says here
        if (TypeFacts.IsNumeric(from) && to is NamedRef ordering
            && ReferenceEquals(ordering.Symbol, _comp.FindModule(["std", "core"])?.Members.LookupLocal("Ordering")))
        {
            if (expr is not BinaryExpr { Operator: BinaryOp.Sub } difference || !expr.Span.File.IsValid)
                return [DiagnosticNote.Help("a comparison answers an 'Ordering', which 'x.totalCompare(y)' of two numbers is")];
            var left = difference.Left is IdentifierExpr or MemberExpr or CallExpr or IndexExpr
                ? _comp.TextOf(difference.Left.Span) : $"({_comp.TextOf(difference.Left.Span)})";
            var compared = $"{left}.totalCompare({_comp.TextOf(difference.Right.Span)})";
            return [DiagnosticNote.Suggest($"a comparison answers an 'Ordering', which '{compared}' is",
                new Replacement(expr.Span, compared, Applicability.NeedsReview))];
        }
        if (TypeFacts.IsNumeric(from) && TypeFacts.IsNumeric(to))
            return [Written($"cast explicitly with 'as {toText}'", expr, $" as {toText}")];
        return [];
    }

    private static LyrType? CopiedElement(LyrType viewed) => viewed switch
    {
        SliceOf slice => slice.Element,
        InlineArrayOf inline => inline.Element,
        _ => null,
    };

    /// <summary>What copies <paramref name="viewed"/> into a new array: <c>toArray()</c> is an inline
    /// array's own; a view has none, and its iterator's collects it.</summary>
    private static string CopySuffix(LyrType viewed) => viewed is SliceOf ? ".iter().toArray()" : ".toArray()";

    /// <summary>A help that is a change: <paramref name="suffix"/> written behind the expression. It
    /// binds to what stands before it, so an expression that is not a name, a member, a call, an
    /// index or a literal goes in parentheses first. Offered for a reader to confirm (a copy or a
    /// narrowing is a choice); words alone where the expression has no place in the source.</summary>
    private DiagnosticNote Written(string message, Expr expr, string suffix)
    {
        if (!expr.Span.File.IsValid) return DiagnosticNote.Help(message);
        var at = new Span(expr.Span.File, expr.Span.End, expr.Span.End);
        var simple = expr is IdentifierExpr or MemberExpr or CallExpr or IndexExpr or IntLiteralExpr or FloatLiteralExpr;
        return DiagnosticNote.Suggest(message, simple
            ? new Replacement(at, suffix, Applicability.NeedsReview)
            : new Replacement(expr.Span, $"({_comp.TextOf(expr.Span)}){suffix}", Applicability.NeedsReview));
    }

    /// <summary>
    /// An untyped literal IS of the target type; it is not converted to it. The side table therefore
    /// has to say so as well, or every later stage takes `let x: int8 = 5` for an `int`.
    /// </summary>
    /// <remarks>Without this step the sema checks the literal fit correctly but keeps noting the
    /// default type; the lowering then produces a `const i64` and pushes it into an i8 slot.</remarks>
    private void AdaptLiteralType(Expr expr, LyrType to)
    {
        while (to is Optional optional) to = optional.Inner; // T to ?T: the literal takes T

        if (to is not PrimitiveType target || !LiteralAdaptsTo(expr, target)) return;

        void RetypePureTree(Expr node)
        {
            _result.SetType(node, target);
            if (node is UnaryExpr { Operator: UnaryOp.Neg } negated)
                RetypePureTree(negated.Operand);
            else if (node is BinaryExpr b)
            {
                RetypePureTree(b.Left);
                RetypePureTree(b.Right);
            }
        }

        if (TryEvalPureInt(expr, out var intVal))
        {
            RetypePureTree(expr);
            if (expr is BinaryExpr || expr is UnaryExpr { Operator: UnaryOp.Neg, Operand: not IntLiteralExpr })
            {
                if (TypeFacts.IsFloat(target))
                    _result.SetAdaptedFloatConstant(expr, (double)intVal);
                else
                {
                    var bits = (ulong)(intVal & new BigInteger(ulong.MaxValue));
                    var mask = target.Kind switch
                    {
                        PrimitiveKind.Int8 or PrimitiveKind.Uint8 => 0xFFUL,
                        PrimitiveKind.Int16 or PrimitiveKind.Uint16 => 0xFFFFUL,
                        PrimitiveKind.Int32 or PrimitiveKind.Uint32 => 0xFFFFFFFFUL,
                        _ => ulong.MaxValue,
                    };
                    _result.SetAdaptedIntConstant(expr, bits & mask);
                }
            }
            return;
        }

        if (HasPureFloatLiteral(expr)
            && TryEvalPureFloat(expr, target.Kind == PrimitiveKind.Float32, out var floatVal))
        {
            RetypePureTree(expr);
            if (expr is BinaryExpr || expr is UnaryExpr { Operator: UnaryOp.Neg, Operand: not FloatLiteralExpr })
                _result.SetAdaptedFloatConstant(expr, floatVal);
            return;
        }

        _result.SetType(expr, target);
        // '-5' is UnaryExpr(Neg, IntLiteral 5); both nodes carry the adapted type.
        if (expr is UnaryExpr { Operator: UnaryOp.Neg } negated)
            _result.SetType(negated.Operand, target);
        // A shift of a literal (03 §1.6 rule 2): the type is its left operand's, and a literal
        // count follows it where it fits, as ShiftOf has it.
        if (expr is BinaryExpr { Operator: BinaryOp.Shl or BinaryOp.Shr } shift)
        {
            AdaptLiteralType(shift.Left, target);
            if (LiteralAdaptsTo(shift.Right, target)) AdaptLiteralType(shift.Right, target);
        }
    }

    /// <summary>
    /// A value type must not contain itself, not even indirectly.
    ///
    /// <para>A struct holds its fields BY SIZE and an enum its payloads, so a value
    /// type that contains itself would be infinitely large. Rust reports "recursive type has
    /// infinite size", C# reports CS0523. For a reference, <c>class Node { next: Node }</c> is
    /// fine: a field holds one machine word.</para>
    ///
    /// <para>What holds a value by size: a field of a struct, a payload of an enum variant, and
    /// through them an optional (<c>?Node</c> is the node and a flag) and a tuple. What breaks
    /// the chain is a reference: a class — <c>Box&lt;T&gt;</c> of <c>std.core</c> is the one made
    /// for it — or an array. Lyric 4 checked structs only and looked through no optional: its
    /// values were heap objects, and <c>enum Tree { Node(Tree, Tree) }</c> ran.</para>
    ///
    /// <para>Without this check the type table would loop forever: a class terminates through
    /// its pre-assigned id, but a value type needs its layout complete before it is finished.</para>
    /// </summary>
    private void CheckValueTypeIsFinite(Decl decl, string name, string kind, ModuleSymbol module)
    {
        if (module.Members.LookupLocal(name) is not TypeSymbol self) return;

        // The path is carried along so the message can name the cycle rather than only its existence:
        // for 'A contains B contains A' that is the whole difference.
        var path = new List<string> { name };
        if (FindValueCycle(self, self, new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance), path))
            _de.Report("LYR-SEM0056", Severity.Error, decl.Span,
                $"{kind} '{name}' contains itself ({string.Join(" -> ", path)}) and would have "
                + "infinite size — a value type cannot hold itself; put the recursive part behind "
                + "a class, such as 'Box<T>' of std.core");
    }

    private bool FindValueCycle(TypeSymbol root, TypeSymbol current,
        HashSet<TypeSymbol> visited, List<string> path)
    {
        if (!visited.Add(current)) return false;

        foreach (var held in HeldByValue(current.Declaration))
        {
            var bound = _binding.Resolve(held);
            if (bound is ImportBindingSymbol import) bound = import.Target;
            if (bound is not TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } nested) continue;

            path.Add(nested.Name);
            if (ReferenceEquals(nested, root) || FindValueCycle(root, nested, visited, path))
                return true;
            path.RemoveAt(path.Count - 1);
        }

        return false;
    }

    /// <summary>The named types a struct or an enum holds by value: its fields or payloads,
    /// looked through an optional and a tuple. An array and a function type are references and
    /// end the walk; so does a class, which the caller sees by its kind.</summary>
    private static IEnumerable<NamedType> HeldByValue(Node? declaration)
    {
        IEnumerable<TypeNode> written = declaration switch
        {
            StructDecl s => s.Members.OfType<FieldDecl>().Select(f => f.Type),
            EnumDecl e => e.Variants.SelectMany(v =>
                (v.TupleFields ?? []).Concat((v.StructFields ?? []).Select(f => f.Type))),
            _ => [],
        };

        static IEnumerable<NamedType> Inside(TypeNode type) => type switch
        {
            NamedType named => [named],
            NullableType optional => Inside(optional.Inner),
            TupleType tuple => tuple.Elements.SelectMany(Inside),
            ArrayType { Length: not null } inline => Inside(inline.Element), // T[N] holds by value
            _ => [],
        };

        return written.SelectMany(Inside);
    }

    /// <param name="coercionSite">Whether the position is a coercion site — an assignment, an
    /// argument, a return, an initializer — where an unsuffixed literal takes the target's type
    /// (§3.1; the caller records the adaptation afterwards) and an integer widens losslessly
    /// (the lowering converts). False where the answer only decides a type
    /// and nothing writes it back — an arm unification — because a yes on either ground alone
    /// leaves the value at its own type while the result claims the target's; coercion happens
    /// after the unification, never inside it.</param>
    /// <summary>The view that only reads which would be taken for one that writes, where a value
    /// of <paramref name="from"/> stands as a <paramref name="to"/>; null where none would.</summary>
    /// <remarks><c>Slice&lt;mut T&gt;</c> goes where <c>Slice&lt;T&gt;</c> is asked, never back. A
    /// function's parameters turn that around. Where a value can be written back — the elements of
    /// an array or of a writing view, a type's arguments — the two are <paramref name="exact"/>ly
    /// alike: through the second name one puts in what the first takes out.</remarks>
    private static SliceOf? Clash(LyrType from, LyrType to, bool exact = false) => (from, to) switch
    {
        (SliceOf f, SliceOf t) when f.ReadOnly != t.ReadOnly && (exact || f.ReadOnly) => f.ReadOnly ? f : t,
        (SliceOf f, SliceOf t) => Clash(f.Element, t.Element, exact || !t.ReadOnly),
        (ArrayOf f, SliceOf t) => Clash(f.Element, t.Element, exact || !t.ReadOnly),
        (InlineArrayOf f, SliceOf t) => Clash(f.Element, t.Element, exact || !t.ReadOnly),
        (ArrayOf f, ArrayOf t) => Clash(f.Element, t.Element, true),
        (InlineArrayOf f, InlineArrayOf t) => Clash(f.Element, t.Element, true),
        (Optional f, Optional t) => Clash(f.Inner, t.Inner, exact),
        (_, Optional t) => Clash(from, t.Inner, exact),
        (TupleOf f, TupleOf t) when f.Elements.Length == t.Elements.Length =>
            FirstClash(f.Elements.Zip(t.Elements), exact),
        (GenericInstance f, GenericInstance t) when ReferenceEquals(f.Definition, t.Definition)
            && f.Arguments.Length == t.Arguments.Length => FirstClash(f.Arguments.Zip(t.Arguments), true),
        (FnType f, FnType t) when f.Parameters.Length == t.Parameters.Length =>
            FirstClash(t.Parameters.Zip(f.Parameters), exact) ?? Clash(f.Return, t.Return, exact),
        (CoroutineOf f, CoroutineOf t) => Clash(f.Yield, t.Yield, exact) ?? Clash(f.Result, t.Result, exact),
        _ => null,
    };

    private static SliceOf? FirstClash(IEnumerable<(LyrType First, LyrType Second)> pairs, bool exact) =>
        pairs.Select(p => Clash(p.First, p.Second, exact)).FirstOrDefault(v => v is not null);

    private bool IsAssignable(Expr expr, LyrType from, LyrType to, bool coercionSite = true)
    {
        if (from.IsError || to.IsError) return true;      // poison: no follow-up errors
        if (from is NeverType) return true;               // the bottom type: panic(...) fits anywhere
        if (KeepsMore(from, to) && _comp.HoldsBorrowsIn(expr.Span.File))
        {
            if (_probing) return false;
            _de.Report(new Diagnostic("LYR-SEM0246", Severity.Error, expr.Span,
                "this function may keep a view it is handed, and a function of this type promises not to: "
                + "write 'keep' before that parameter in the function type, or keep a copy inside",
                SayItInTheFunctionType(from, to)));
            return true;
        }
        if (_comp.FollowKeeps && !_probing && from is SliceOf { ReadOnly: true, Written: not null } passed
            && to is SliceOf { ReadOnly: true, Written: not null } into && _comp.HoldsBorrowsIn(expr.Span.File))
            _handedOn.Add((passed, into, expr.Span));
        if (Clash(from, to) is { } readOnly && _comp.HoldsBorrowsIn(expr.Span.File))
        {
            // an arm unification asks both ways and takes the one that holds: no error of its own
            if (_probing || !coercionSite) return false;
            var note = readOnly.WriteNote();
            _de.Report(new Diagnostic("LYR-SEM0247", Severity.Error, expr.Span,
                from is SliceOf or Optional && to is SliceOf or Optional
                    ? "this view is only read, and here it goes where it is written through: that takes a "
                      + "'Slice<mut T>', or a copy of the elements"
                    : "a view that only reads and one that writes meet here, inside a type that carries them: "
                      + "there they have to be alike, 'Slice<mut T>' on both sides or on neither",
                note is { } n ? [n] : null));
            return true;
        }
        if (LyrType.Equal(from, to)) return true;
        // An associated type a constraint fixes is its answer inside any type (05 §8 rule 5).
        if (MentionsAssoc(from) || MentionsAssoc(to))
        {
            var (fixedFrom, fixedTo) = (ReduceFixed(from), ReduceFixed(to));
            if (!LyrType.Equal(fixedFrom, from) || !LyrType.Equal(fixedTo, to))
                return IsAssignable(expr, fixedFrom, fixedTo, coercionSite);
        }
        if (to is Optional inner)                          // T to ?T, widening
        {
            if (from is NullType || IsAssignable(expr, from, inner.Inner, coercionSite)) return true;
            // Through the optional (03 §3.1): a '?T' where a '?U' is expected, when a 'T' stands
            // where a 'U' is — null stays null, a value is coerced. Wrapping goes first, so a
            // '?int' where '??int' is expected stays a present '??int'. Not to a C function's
            // pointer nor from an inline array: those coercions mark or test the expression
            // itself, and the expression here is the optional.
            return coercionSite && from is Optional held
                && inner.Inner is not FnType { IsC: true } && held.Inner is not InlineArrayOf
                && IsAssignable(expr, held.Inner, inner.Inner, coercionSite);
        }
        if (from is NullType) return false;

        // A coroutine that cannot throw fits where one that may is expected: the target promises
        // its readers a 'try', and a value that never throws keeps that promise. The way back is
        // the hole this rule exists for and stays refused — a throwing coroutine in a plain slot
        // is exactly how the demand used to disappear (#73).
        // So does one whose set the target's covers, as for a function value.
        if (to is CoroutineOf wanted && from is CoroutineOf given
            && given.Throws.All(t => wanted.Throws.Any(w => ThrownCoveredBy(t, w, _currentModule))))
            return LyrType.Equal(given.Yield, wanted.Yield) && LyrType.Equal(given.Result, wanted.Result);

        // A task that cannot throw fits where one that may is expected (10 §2), for the same reason.
        // So does one whose error the target's set covers, as for a coroutine.
        if (to is GenericInstance { Throws: { } wantedError } wantedTask && from is GenericInstance { Throws: var givenError } givenTask
            && ReferenceEquals(wantedTask.Definition, givenTask.Definition))
            return LyrType.Equal(givenTask with { Throws = null }, wantedTask with { Throws = null })
                   && (givenError is null || ThrownAfter([givenError]).All(t => ThrownAfter([wantedError]).Any(w => ThrownCoveredBy(t, w, _currentModule))));

        // A function value that throws less fits where one may throw more: the same
        // parameters and return — no variance — and its set covered by the target's. Free
        // at run time, since every function value takes the error slot; never the way back, which
        // is how the demand to mark a call would vanish.
        // A Lyric function as a C function's pointer: of the same signature, and one C can call —
        // named, or a lambda that captures nothing —, through a trampoline the emitter writes.
        if (to is FnType { IsC: true } cWanted && from is FnType { IsC: false } lyricFn)
        {
            if (!coercionSite || !FitsFunctionType(lyricFn, cWanted with { IsC = false }) || !IsCCallbackSource(expr))
                return false;
            if (!_probing) _result.MarkCCallback(expr);
            return true;
        }
        if (to is FnType wantedFn && from is FnType givenFn && FitsFunctionType(givenFn, wantedFn)) return true;

        if (coercionSite && to is SliceOf view && from is ArrayOf whole && LyrType.Equal(whole.Element, view.Element))
            return true;                                                                    // T[] to Slice<T>, A2
        if (coercionSite && to is StringViewType && from is PrimitiveType { Kind: PrimitiveKind.String })
            return true;                                                                    // string to StringView
        if (coercionSite && to is SliceOf viewOfInline && from is InlineArrayOf inlineArray
            && LyrType.Equal(inlineArray.Element, viewOfInline.Element))
        {
            // T[N] to Slice<T>: where the array lies in the heap; otherwise the refusal is
            // reported here, with its reason, and no second message follows.
            if (_probing) return false; // a probe has no array to say where it lies, and reports nothing
            ViewOfInline(expr, inlineArray, expr.Span);
            return true;
        }
        if (coercionSite && to is PrimitiveType pt && LiteralAdaptsTo(expr, pt)) return true; // literal fit
        if (coercionSite && TypeFacts.Widens(from, to)) return true;                           // int8 to int, T1c
        if (coercionSite && PointerTypes.Widens(from, to)) return true;                         // *mut T to *T, any to *void
        if (ImplementsInterface(from, to)) return true;   // T to I when T :: [I]
        // Every struct, class and enum value is an 'Any' at the transition: the empty
        // interface asks nothing, so nothing has to be declared. A built-in's value
        // too, in its box ('let a: Any = 5', 05 §9 rule 1).
        if (IsAny(to) && (TypeFacts.SymbolOf(from) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                          || BoxesAsBuiltin(from)))
            return true;
        // A child interface value where a parent is expected: a coercion, the parent's
        // table found at the transition through the concrete type's conformance list.
        if (TypeFacts.KindOf(from) == TypeSymbolKind.Interface && TypeFacts.KindOf(to) == TypeSymbolKind.Interface
            && TypeFacts.SymbolOf(from) is { } child && TypeFacts.SymbolOf(to) is { } parent && !ReferenceEquals(child, parent)
            && ImplementsWithExtensions(child, parent, to, from is GenericInstance childInstance ? SubstMap(childInstance) : EmptySubst))
            return true;
        return false;
    }

    /// <summary>Whether a function value of type <paramref name="given"/> may stand where
    /// <paramref name="wanted"/> is expected: one signature, its set covered by the
    /// wanted one's — equal sets included.</summary>
    private bool FitsFunctionType(FnType given, FnType wanted) =>
        given.Parameters.Length == wanted.Parameters.Length
        && given.Parameters.Zip(wanted.Parameters).All(p => LyrType.Equal(p.First, p.Second))
        && LyrType.Equal(given.Return, wanted.Return)
        && FnType.SamePlaces(given, wanted)
        && given.IsC == wanted.IsC
        && given.Throws.All(t => wanted.Throws.Any(w => ThrownCoveredBy(t, w, _currentModule)));

    /// <summary>What C can call through a trampoline: a function by its name — free or static, with
    /// a body and no type parameters — or a lambda that captures nothing. A closure's state has
    /// nowhere to go in a C function's pointer.</summary>
    private bool IsCCallbackSource(Expr expr) => expr switch
    {
        LambdaExpr lambda => !_result.IsInlineLambda(lambda) && _result.CapturesOf(lambda) is { Symbols.Count: 0, CapturesThis: false },
        IdentifierExpr or MemberExpr => _result.RefOf(expr) is FunctionSymbol
        {
            Generics.Length: 0, Declaration: FunctionDecl { Body: not null, Extern: null, IsMacro: false },
        } named && (named.IsStatic || ReferenceEquals(named.Home?.Members.LookupLocal(named.Name), named)),
        _ => false,
    };

    /// <summary>
    /// A type written for a value — a binding's, a parameter's, a return — that is an interface no
    /// value of arises, or an optional of one (05 §7 rule 3): said once where it is written
    /// (<c>LYR-SEM0126</c>), and the error type from there on, so its uses and its calls say nothing
    /// more. Silent where <paramref name="at"/> is null — a
    /// signature read again. Within the type too, where a value of it holds values of another —
    /// an element of an array, a view or a tuple, a type argument (<c>List&lt;Equatable&gt;</c>), and
    /// a field's type.
    /// </summary>
    private LyrType ValueTypeAt(LyrType type, Span? at)
    {
        if (type.IsError) return type;
        if (ConstraintWithin(type) is not var (inner, iface, reason)) return type;
        var outer = type;
        while (outer is Optional { Inner: var wrapped }) outer = wrapped;
        if (at is { } span)
            _de.Report("LYR-SEM0126", Severity.Error, span,
                $"'{TypeFacts.Display(inner)}'"
                + (LyrType.Equal(inner, outer) ? "" : $" (in '{TypeFacts.Display(type)}')")
                + $" is usable as a constraint only, not as the type of a value — {reason}; "
                + $"write 'fn f<T :: [{iface.Name}]>(…)'");
        return LyrType.Error;
    }

    /// <summary>The first interface no value of arises that a value of the type would hold: the
    /// type itself through its optionals, an element of an array, a view or a tuple, a type
    /// argument — with the reason <see cref="ValueUsable"/> gives.</summary>
    private (LyrType Inner, TypeSymbol Iface, string Reason)? ConstraintWithin(LyrType type)
    {
        var inner = type;
        while (inner is Optional { Inner: var wrapped }) inner = wrapped;
        switch (inner)
        {
            case ArrayOf a: return ConstraintWithin(a.Element);
            case SliceOf s: return ConstraintWithin(s.Element);
            case InlineArrayOf ia: return ConstraintWithin(ia.Element);
            case TupleOf t:
                foreach (var element in t.Elements)
                    if (ConstraintWithin(element) is { } inElement) return inElement;
                return null;
            case GenericInstance g:
                foreach (var argument in g.Arguments)
                    if (ConstraintWithin(argument) is { } inArgument) return inArgument;
                break;
        }
        if (TypeFacts.KindOf(inner) != TypeSymbolKind.Interface || TypeFacts.SymbolOf(inner) is not { } iface)
            return null;
        // ValueUsable reads the interface's members' signatures, which come here again: an
        // interface being asked about counts as usable inside its own question
        if (!_askedForValue.Add(iface)) return null;
        try
        {
            return ValueUsable(iface, out var reason, inner) ? null : (inner, iface, reason);
        }
        finally { _askedForValue.Remove(iface); }
    }

    /// <summary>The interfaces <see cref="ValueTypeAt"/> is asking about.</summary>
    private readonly HashSet<TypeSymbol> _askedForValue = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether an interface can be the type of a VALUE: not when a member
    /// names <c>Self</c> outside the receiver, is static, or is generic — a table slot holds one
    /// function for every conformer, and such a member has no one function. Such an interface is
    /// a constraint, and the diagnostic says so where a value of it would arise.
    /// <para>An interface with associated types is a value's type where <paramref name="instance"/>
    /// answers every one of them — fixed, <c>Iterator&lt;Item = int&gt;</c>, or by the interface's
    /// default, its <c>Error</c> —; a member typed by <c>Self.Item</c> then has one
    /// signature for every value.</para>
    /// </summary>
    private bool ValueUsable(TypeSymbol iface, out string reason, LyrType? instance = null)
    {
        foreach (var part in Conformance.WithParents(iface, _binding))
            foreach (var symbol in part.Members.Symbols)
            {
                // A value fixes its associated types, 'Iterator<Item = int>',
                // or leaves one to the interface's default. Asked before 'Self', which 'Self.Item'
                // mentions as well.
                if (symbol is AssociatedTypeSymbol assoc
                    && (instance is null || ResolveAssociated(instance, assoc) is AssocOf))
                {
                    reason = instance is null
                        ? $"it declares the associated type '{assoc.Name}', and a value of it fixes that type — '{iface.Name}<{assoc.Name} = …>'"
                        : $"its associated type '{assoc.Name}' is not fixed — '{iface.Name}<{assoc.Name} = …>'";
                    return false;
                }
                if (symbol is GlobalSymbol constant)
                { reason = $"it declares the static member '{constant.Name}'"; return false; }
                if (symbol is not FunctionSymbol fn) continue;
                if (fn.IsStatic) { reason = $"it declares the static member '{fn.Name}'"; return false; }
                // A generic member, with a body too: one function per
                // instantiation, and no slot holds that. Not a private helper, which is no member
                // of the contract.
                if (fn.Generics.Length > 0
                    && (fn.Declaration is FunctionDecl { Body: null }
                        || fn.Declaration is FunctionDecl { IsPrivateHelper: false }))
                { reason = $"its member '{fn.Name}' is generic, reached through a constraint alone"; return false; }
            }
        foreach (var part in Conformance.WithParents(iface, _binding))
            foreach (var symbol in part.Members.Symbols)
            {
                if (symbol is not FunctionSymbol fn) continue;
                // (A generic interface's members are the first loop's.)
                // 'Self.Item' is an answer the value's type fixes; 'Self' itself — 'equals(o: Self)' —
                // is the one type no table has a function for.
                if (part.SelfParam is { } self && FnTypeOf(fn) is { } signature
                    && signature.Parameters.Append(signature.Return)
                        .Any(t => instance is not GenericInstance { Fixations.Length: > 0 } ? MentionsParam(t, self) : NamesSelfItself(t, self)))
                { reason = $"its member '{fn.Name}' names 'Self'"; return false; }
            }
        reason = "";
        return true;
    }

    /// <summary>Whether a type names <paramref name="self"/> other than as the base of an associated
    /// type, <c>Self.Item</c>: what a fixed value of the interface does not answer.</summary>
    private static bool NamesSelfItself(LyrType type, GenericParamSymbol self) => type switch
    {
        TypeParamType tp => ReferenceEquals(tp.Param, self),
        AssocOf { Base: TypeParamType } => false,
        AssocOf a => NamesSelfItself(a.Base, self),
        Optional o => NamesSelfItself(o.Inner, self),
        ArrayOf a => NamesSelfItself(a.Element, self),
        SliceOf s => NamesSelfItself(s.Element, self),
        InlineArrayOf ia => NamesSelfItself(ia.Element, self),
        TupleOf tu => tu.Elements.Any(e => NamesSelfItself(e, self)),
        FnType f => f.Parameters.Any(p => NamesSelfItself(p, self)) || NamesSelfItself(f.Return, self),
        GenericInstance g => g.Arguments.Any(a => NamesSelfItself(a, self)),
        _ => false,
    };

    private static bool MentionsParam(LyrType type, GenericParamSymbol param) => type switch
    {
        TypeParamType tp => ReferenceEquals(tp.Param, param),
        AssocOf a => MentionsParam(a.Base, param),
        Optional o => MentionsParam(o.Inner, param),
        ArrayOf a => MentionsParam(a.Element, param),
        SliceOf s => MentionsParam(s.Element, param),
        InlineArrayOf ia => ReferenceEquals(ia.Param, param) || MentionsParam(ia.Element, param),
        TupleOf tu => tu.Elements.Any(e => MentionsParam(e, param)),
        FnType f => f.Parameters.Any(p => MentionsParam(p, param)) || MentionsParam(f.Return, param)
                    || f.Throws.Any(t => MentionsParam(t, param)),
        GenericInstance g => g.Arguments.Any(a => MentionsParam(a, param)),
        RangeOf r => MentionsParam(r.Element, param),
        CoroutineOf c => MentionsParam(c.Yield, param) || MentionsParam(c.Result, param),
        ThrownSet set => set.Members.Any(m => MentionsParam(m, param)),
        _ => false,
    };

    /// <summary>Why a type that conforms is no value of a fixed interface: the first
    /// associated type it answers otherwise than the value — <c>'Countdown' answers 'Error' with
    /// 'Oops', the value with 'never'</c>. <c>null</c> where that is not the reason.</summary>
    private string? FixationMismatch(LyrType from, LyrType to)
    {
        if (to is not GenericInstance { Definition.Kind: TypeSymbolKind.Interface, Fixations.Length: > 0 } face) return null;
        if (!Satisfies(from, face.Definition, new NamedRef(face.Definition))) return null;
        foreach (var member in Conformance.WithParents(face.Definition, _binding).SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>()))
        {
            var answered = ReduceFixed(ResolveAssociated(from, member));
            var asked = ResolveAssociated(face, member);
            if (!LyrType.Equal(answered, asked))
                return $"'{TypeFacts.Display(from)}' answers '{member.Name}' with '{TypeFacts.Display(answered)}', "
                       + $"the value with '{TypeFacts.Display(asked)}'";
        }
        return null;
    }

    /// <summary>
    /// Nominal subtyping: a value may stand wherever one of its declared interfaces is expected.
    ///
    /// <para>In THIS direction only. The way back — an interface to a class — would be a downcast, and
    /// the language has none: <c>as</c> converts between numeric types only. An interface value
    /// therefore needs no runtime type check.</para>
    ///
    /// <para>The question itself is answered by <see cref="Conformance"/>, the same place the
    /// conformance check and the IR lowering ask.</para>
    /// </summary>
    private bool ImplementsInterface(LyrType from, LyrType to)
    {
        // The target may be a generic interface ('Src<int>'), in which case it is a GenericInstance
        // rather than a NamedRef. Without this case every assignment to a generic interface is a type
        // error and 'Iterator<T>' is unusable.
        if (TypeFacts.KindOf(to) != TypeSymbolKind.Interface) return false;
        var target = TypeFacts.SymbolOf(to)!;

        // A value of an interface with its associated types fixed holds a type that
        // answers EVERY one of them as the value does — the fixed ones as written, the others as
        // the interface's default: a throwing iterator is no 'Iterator<Item = int>', whose 'Error'
        // is 'never', or a call through the value would throw what its type says it cannot. The
        // table rows are built by the same rule.
        // A type parameter answers through its constraints' fixations, and one they leave open is
        // no answer: its instance may throw.
        if (to is GenericInstance { Fixations.Length: > 0 } face && !LyrType.Equal(from, to)
            && !Conformance.WithParents(target, _binding)
                .SelectMany(part => part.Members.Symbols.OfType<AssociatedTypeSymbol>())
                .All(member => LyrType.Equal(ReduceFixed(ResolveAssociated(from, member)), ResolveAssociated(face, member))))
            return false;

        // Conformance may be DECLARED ('class P :: [I]') or come from a visible 'extend P :: [I]'.
        // Both are the same question, so one function answers it.
        //
        // 'to' is passed on as a whole rather than only its symbol: 'Src<int>' and 'Src<string>' are
        // the same symbol and different types. Without that, an assignment to a generic interface is
        // unsound.
        if (TypeFacts.SymbolOf(from) is { } source)
            return ImplementsWithExtensions(source, target, to,
                from is GenericInstance instance ? SubstMap(instance) : EmptySubst);

        // A built-in's value conforms through std.core's blocks on it, and goes into its interface
        // in a box: 'let d: Display = 5;', 'f(1, "two")' for 'f(xs: Display...)'.
        if (BoxesAsBuiltin(from))
            return Satisfies(from, target, to);
        // A shape's value conforms through a block on its constructor or a blanket block, and goes
        // into its interface in a box as a built-in's does (05 §13 rule 6).
        if (IsShape(from))
            return Satisfies(from, target, to);
        // A coroutine's shape is what it yields and returns (rule 6): a block gives it the interface.
        // What it is built in is left out, those conformances having no table to box into.
        if (from is CoroutineOf && BlockConforms(from, target, to, shapes: true))
            return true;

        // A type parameter satisfies what its constraints demand. It has no symbol of its own, so it
        // stands here beside rather than inside SymbolOf.
        // Through the constraint's chain: 'this' in a default is 'Self', and passes as its
        // interface and as a parent of it, as an interface value does.
        return from is TypeParamType parameter
               && parameter.Param.Constraints.Any(c =>
                   NodeReaches(c, _currentModule?.Members ?? _comp.Builtins, target, to, EmptySubst, parameter));
    }

    private bool LiteralAdaptsTo(Expr expr, PrimitiveType target)
    {
        if (TryEvalPureInt(expr, out var intVal))
        {
            if (TypeFacts.IsInteger(target)) return BigIntFits(intVal, target.Kind);
            // An integer literal adapts to a float only EXACTLY (§3.1): 2^53+1 meeting a
            // 'float' is the ordinary assignment error, never a silent rounding.
            if (TypeFacts.IsFloat(target))
            {
                var mag = BigInteger.Abs(intVal);
                return mag <= ulong.MaxValue && TypeFacts.IntLiteralExactInFloat((ulong)mag, target.Kind);
            }
            return false;
        }
        // A shift of an untyped literal is untyped as the literal is (03 §1.6 rule 2; Go's rule
        // for a constant shifted by a variable): it is what its left operand would be without
        // the shift, so it adapts wherever that literal would — 'flags & (1 << bit)' is the
        // flags' type, whatever 'bit' is. The count has no say. Lyric 5: there the two sides
        // of a shift are not unified.
        if (TypeFacts.IsInteger(target)
            && expr is BinaryExpr { Operator: BinaryOp.Shl or BinaryOp.Shr, Left: var shifted, Right: var count }
            && !TryEvalPureInt(count, out _))
            return LiteralAdaptsTo(shifted, target);
        if (HasPureFloatLiteral(expr) && TryEvalPureFloat(expr, single: false, out _) && TypeFacts.IsFloat(target)) return true;
        return false;
    }

    private static bool IsUntypedNumericExpr(Expr expr) =>
        TryEvalPureInt(expr, out _)
        || (HasPureFloatLiteral(expr) && TryEvalPureFloat(expr, single: false, out _))
        || (expr is BinaryExpr { Operator: BinaryOp.Shl or BinaryOp.Shr, Left: var shifted } && IsUntypedNumericExpr(shifted));

    private static bool BigIntFits(BigInteger value, PrimitiveKind target)
    {
        var neg = value < 0;
        var mag = neg ? -value : value;
        return mag <= ulong.MaxValue && TypeFacts.IntLiteralFits(neg, (ulong)mag, target);
    }

    private static bool TryEvalPureInt(Expr expr, out BigInteger value)
    {
        switch (expr)
        {
            case IntLiteralExpr { Suffix: null } n:
                value = n.Value;
                return true;
            case UnaryExpr { Operator: UnaryOp.Neg, Operand: var inner } when TryEvalPureInt(inner, out var v):
                value = -v;
                return true;
            case BinaryExpr { Operator: var op, Left: var left, Right: var right }
                when op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem
                    or BinaryOp.BitAnd or BinaryOp.BitOr or BinaryOp.BitXor or BinaryOp.Shl or BinaryOp.Shr
                    && TryEvalPureInt(left, out var lv) && TryEvalPureInt(right, out var rv):
                switch (op)
                {
                    case BinaryOp.Add: value = lv + rv; return true;
                    case BinaryOp.Sub: value = lv - rv; return true;
                    case BinaryOp.Mul: value = lv * rv; return true;
                    case BinaryOp.Div: if (rv == 0) { value = 0; return false; } value = lv / rv; return true;
                    case BinaryOp.Rem: if (rv == 0) { value = 0; return false; } value = lv % rv; return true;
                    case BinaryOp.BitAnd: value = lv & rv; return true;
                    case BinaryOp.BitOr: value = lv | rv; return true;
                    case BinaryOp.BitXor: value = lv ^ rv; return true;
                    case BinaryOp.Shl:
                        if (rv < 0 || rv > 128) { value = 0; return false; }
                        value = lv << (int)rv;
                        return true;
                    case BinaryOp.Shr:
                        if (rv < 0 || rv > 128) { value = 0; return false; }
                        value = lv >> (int)rv;
                        return true;
                }
                break;
        }
        value = 0;
        return false;
    }

    private static bool HasPureFloatLiteral(Expr expr) => expr switch
    {
        FloatLiteralExpr { Suffix: null } => true,
        UnaryExpr { Operator: UnaryOp.Neg, Operand: var inner } => HasPureFloatLiteral(inner),
        BinaryExpr { Operator: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem, Left: var l, Right: var r }
            => HasPureFloatLiteral(l) || HasPureFloatLiteral(r),
        _ => false,
    };

    /// <summary>
    /// What the program would have computed: <paramref name="single"/> rounds every value to
    /// <c>float32</c> where it arises, since a sum of three rounded once at the end is not the sum
    /// rounded at each step.
    /// </summary>
    private static bool TryEvalPureFloat(Expr expr, bool single, out double value)
    {
        switch (expr)
        {
            case FloatLiteralExpr { Suffix: null } f:
                value = Held(f.Value);
                return true;
            case IntLiteralExpr { Suffix: null } n:
                value = Held((double)n.Value);
                return true;
            case UnaryExpr { Operator: UnaryOp.Neg, Operand: var inner } when TryEvalPureFloat(inner, single, out var v):
                value = -v;
                return true;
            case BinaryExpr { Operator: var op, Left: var left, Right: var right }
                when op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div or BinaryOp.Rem
                    && TryEvalPureFloat(left, single, out var lv) && TryEvalPureFloat(right, single, out var rv):
                value = Held(op switch
                {
                    BinaryOp.Add => lv + rv,
                    BinaryOp.Sub => lv - rv,
                    BinaryOp.Mul => lv * rv,
                    BinaryOp.Div => lv / rv,
                    _ => lv % rv,
                });
                return true;
        }
        value = 0;
        return false;

        double Held(double exact) => single ? (float)exact : exact;
    }

}
