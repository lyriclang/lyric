using System.Globalization;
using System.Numerics;
using Lyric.AST;
using Lyric.Core;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    // --- expressions ---

    // 'expected' is the context type of the position: the binding type, the return type, a field type.
    // Only the forms that need it use it — an empty array literal, a contextual enum variant
    // construction; everything else ignores it.
    /// <summary>
    /// How deeply a type or an expression may nest before the CHECK refuses (§12.4).
    ///
    /// <para>A separate bound from the parser's, and it has to be: the parse can accept what this
    /// walk cannot carry. A chain of a hundred thousand <c>+</c> is read by a LOOP and builds a
    /// left-leaning tree a hundred thousand deep — shallow to read, deep to walk — and it took the
    /// process down in <c>Compute</c>. A wall of <c>[]</c> did the same in <c>ResolveType</c> while
    /// the parser shrugged. That is also why §12.1 gives the two stages their own codes.</para>
    ///
    /// <para>The same number as the parser's, so a program is either accepted by both or refused
    /// by the earlier one, which reports at the better position.</para>
    /// </summary>
    private const int MaxNesting = Parsing.Parser.MaxNesting;

    private int _depth;

    /// <summary>Thrown when the bound is reached, caught once by <c>Check</c>. The same shape as
    /// the parser's, for the same reason: the recursion has to stop, and no frame between here and
    /// the top has anything sensible to return.</summary>
    private sealed class NestingTooDeep(Span at) : Exception
    {
        public Span At { get; } = at;
    }

    private LyrType Deeper(Span at)
    {
        _depth--;
        throw new NestingTooDeep(at);
    }

    private LyrType CheckExpr(Expr expr, SymbolTable scope, LyrType? expected = null)
    {
        PollCancel();
        // A compound assignment's target, met again as its operator's left side (CheckAssign).
        if (ReferenceEquals(expr, _typedTarget)) return _result.TypeOf(expr) ?? LyrType.Error;
        if (++_depth > MaxNesting || !StackGuard.HasRoom()) return Deeper(expr.Span);
        if (_marker is not null) NoteMarkerPosition(expr, expected);
        try { return CheckExprInner(expr, scope, expected); }
        finally { _depth--; }
    }

    /// <summary>The target of the compound assignment being checked: typed where it is written,
    /// and not a second time where the operator reads it — it is one expression, evaluated at
    /// one place, and what is wrong with it is said once ('y += 1' without a 'y' said it
    /// twice).</summary>
    private Expr? _typedTarget;

    private LyrType CheckExprInner(Expr expr, SymbolTable scope, LyrType? expected)
    {
        var type = CheckTarget(expr, scope, expected);
        if (type is not NonValueType nv) return type;

        _de.Report("LYR-SEM0052", Severity.Error, expr.Span,
            $"'{nv.Symbol.Name}' is a {nv.Kind}, not a value{ValueHintFor(nv.Symbol)}");

        _result.SetType(expr, LyrType.Error);
        return LyrType.Error;
    }

    /// <summary>
    /// What to suggest for a TYPE standing where a value belongs.
    ///
    /// <para>The suggestion used to be <c>'X { … }'</c> for every type symbol there is, and only a
    /// struct or a class can take that advice. An enum is built through a variant, an interface is
    /// not built at all, and <c>let i = int;</c> was answered with "did you mean 'int { … }'?" —
    /// a form of the language that does not exist. A suggestion costs the reader the time it takes
    /// to try it, so a wrong one is worse than none.</para>
    ///
    /// <para>An ALIAS gets none either, deliberately: <c>type A = MyStruct</c> could take the
    /// brace form and <c>type A = int</c> could not, and telling them apart here means resolving
    /// the alias in a scope this method does not have. Silence is the answer that is never
    /// wrong.</para>
    /// </summary>
    private static string ValueHintFor(Symbol symbol) => symbol switch
    {
        TypeSymbol { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class } t
            => $" — did you mean '{t.Name} {{ … }}'?",
        TypeSymbol { Kind: TypeSymbolKind.Enum, Declaration: EnumDecl { Variants: [var first, ..] } } e
            => $" — did you mean a variant, such as '{e.Name}.{first.Name}'?",
        _ => "",
    };

    /// <summary>
    /// Like <see cref="CheckExpr"/>, but leaves a <see cref="NonValueType"/> standing. Only for the
    /// TARGET OF A MEMBER ACCESS, where a type or module name is legitimate (<c>Point.new(…)</c>,
    /// <c>console.println(…)</c>) and <c>CheckMember</c> continues through the symbol anyway, not
    /// through the type.
    /// </summary>
    private LyrType CheckTarget(Expr expr, SymbolTable scope, LyrType? expected = null)
    {
        var type = Compute(expr, scope, expected);
        _result.SetType(expr, type);
        return type;
    }

    private LyrType Compute(Expr expr, SymbolTable scope, LyrType? expected)
    {
        switch (expr)
        {
            case IntLiteralExpr il: return il.Suffix is { } isx ? IntSuffixType(isx) : LyrType.Int;
            case FloatLiteralExpr fl: return fl.Suffix is { } fsx ? FloatSuffixType(fsx) : LyrType.Float;
            case StringLiteralExpr: return LyrType.String;
            case ByteStringExpr: return new ArrayOf(new PrimitiveType(PrimitiveKind.Uint8));
            case CharLiteralExpr: return LyrType.Char;
            case BoolLiteralExpr: return LyrType.Bool;
            case NullLiteralExpr: return LyrType.Null;
            case IdentifierExpr id: return CheckIdentifier(id, scope, expected);
            case ImplicitMemberExpr im: return CheckImplicitMember(im, expected);
            case ThisExpr t:
                if (_currentThis is not null) return _currentThis;
                return Report(t.Span, "LYR-SEM0008", "'this' is only valid inside a method");
            case UnaryExpr { Operator: UnaryOp.Place } mark when expected is not null && PointerExpected(expected):
                return CheckAddress(mark, scope, expected);
            case UnaryExpr u: return CheckUnary(u, scope);
            case PostfixExpr p: return CheckPostfix(p, scope);
            // '[x] * 64' where a 'T[64]' is expected builds the inline array at compile time:
            // the count is fixed when compiling and equal to the type's length.
            case BinaryExpr { Operator: BinaryOp.Mul, Left: ArrayLitExpr { Elements.Length: 1 } one } repeat
                when expected is InlineArrayOf inline && FixedCount(repeat.Right, scope) is { } made:
            {
                var element = CheckExpr(one.Elements[0], scope, inline.Element);
                CheckAssignable(one.Elements[0], element, inline.Element, one.Elements[0].Span);
                _result.SetType(one, inline);
                if (CheckExpr(repeat.Right, scope, LyrType.Int) is var counted && !counted.IsError && !TypeFacts.IsInteger(counted))
                    return Report(repeat.Right.Span, "LYR-SEM0001", $"a count is an integer, not '{TypeFacts.Display(counted)}'");
                if (made.Parameter is null && CountOverflow(repeat.Right, scope) is { } overflow)
                    return Report(overflow.Span, "LYR-SEM0244",
                        $"the count cannot be computed for a length: arithmetic overflow in '{overflow.Type}' (LYR-RT0002 at run time)");
                if (!ReferenceEquals(made.Parameter, inline.Param) || made.Parameter is null && made.Number != inline.Length)
                    return Report(repeat.Span, "LYR-SEM0228",
                        $"'{TypeFacts.Display(inline)}' holds {inline.Param?.Name ?? inline.Length.ToString(CultureInfo.InvariantCulture)} "
                        + $"elements; the repetition makes {made.Parameter?.Name ?? made.Number.ToString(CultureInfo.InvariantCulture)}");
                return inline;
            }
            case BinaryExpr b: return CheckBinary(b, scope);
            case AssignExpr a: return CheckAssign(a, scope);
            case RangeExpr r: return CheckRange(r, scope);
            case CastExpr c: return CheckCast(c, scope);
            case TypeTestExpr tt: return CheckTypeTest(tt, scope);
            case IndexExpr ix: return CheckIndex(ix, scope);
            case FieldByInfoExpr byInfo: return CheckFieldByInfo(byInfo, scope, expected);
            case PayloadByInfoExpr payload: return CheckPayloadByInfo(payload, scope, expected);
            case ComptimeIfExpr cif: return CheckComptimeIfExpr(cif, scope, expected);
            case VariantInitExpr vi: return CheckVariantInitByInfo(vi, scope, expected);
            case ArrayLitExpr arr: return CheckArrayLit(arr, scope, expected);
            case WithExpr w: return CheckWith(w, scope);
            case TupleLitExpr tu: return CheckTupleLiteral(tu, scope, expected);
            case InterpolatedStringExpr fs:
                return CheckInterpolation(fs, scope);
            case ErrorExpr: return LyrType.Error;

            case CallExpr { Callee: FieldByInfoExpr byInfoCallee } call: return CheckVariantCallByInfo(call, byInfoCallee, scope, expected);
            case CallExpr call: return CheckCall(call, scope, expected);
            case MemberExpr mem:
            {
                var before = _de.Count;
                var type = CheckMember(mem, scope, expected);
                if (!type.IsError)
                {
                    RequireUnsafeUnionRead(mem);
                    RefuseOptionalBits(mem);
                }
                if (!_calleePosition.Contains(mem) && !type.IsError)
                    type = CheckMemberValue(mem, type, scope, expected);
                // a local that hides a module or a prelude name, where the member is the hidden one's
                if (type is ErrorType && _de.Count > before && ShadowNote(mem) is { } shadow)
                    _de.AddNote(before, d => d.Severity == Severity.Error && d.Span.Start >= mem.Span.Start && d.Span.End <= mem.Span.End, shadow);
                return type;
            }
            case StructInitExpr si: return si.Rounds.Length > 0 || si.Fields.Any(f => f.Info is not null)
                ? CheckInitWithRounds(si, scope, expected) : CheckStructInit(si, scope, expected);
            case TypePathExpr tp: return CheckTypePath(tp, scope, expected);
            case IfExpr iff: return CheckIfExpr(iff, scope, expected);
            case BlockExpr block: return CheckBlockExpr(block, scope, expected);
            case LoopExpr loop: return CheckLoop(loop, scope, expected);
            case LetCondExpr lc:
                // Reached only OUTSIDE an if/while head, where CheckIf/CheckWhile take it first.
                _de.Report("LYR-SEM0098", Severity.Error, lc.Span,
                    "a 'let' condition belongs directly in 'if (…)' or 'while (…)' — it cannot be combined or nested");
                CheckExpr(lc.Initializer, scope);
                BindPoison(lc.Pattern, new SymbolTable(scope));
                return LyrType.Bool;
            case MatchExpr ma:
            {
                var armSpans = new List<Span>();
                var armExprs = new List<Expr?>();
                var armTypes = CheckMatch(ma, ma.Scrutinee, ma.Arms, scope, asExpression: true, expected, armSpans, armExprs);
                // No arm delivers a value — every one is a block that leaves: the match never
                // produces anything, and 'never' says so; the lowering seals it as diverging.
                if (armTypes.Count == 0 && ma.Arms.Length > 0) return LyrType.Never;
                // With a context the arms were checked against it inside; the match HAS it.
                if (expected is not null && !expected.IsError) return expected;
                return UnifyArms(armTypes, ma.Span, armSpans: armSpans, armExprs: armExprs);
            }
            case LambdaExpr lam: return CheckLambda(lam, scope, expected);
            case ComptimeExpr ct: return CheckComptime(ct, scope, expected);
            // an unexpanded site: the expander replaces it before the module is
            // checked for real; this is the pre-expansion pass, whose findings are buffered
            case MacroCallExpr: return LyrType.Error;
            case QuoteExpr q: return CheckQuote(q, scope, expected);
            case SpliceExpr s: return Report(s.Span, "LYR-SEM0193", "a splice '#{...}' stands inside a 'quote' only");
            case ThrowExpr te:
            {
                // The same rule as the statement (SEM0030); the difference is the type. 'never'
                // fits anywhere (IsAssignable) and drops out of every unification, so
                // 'x ?? throw e' is 'T' and a throwing arm leaves the other arms' type alone.
                CheckThrown(CheckExpr(te.Value, scope), te.Span);
                return LyrType.Never;
            }
            // The 'try' family: the types here; what each form covers —
            // which sites, where they propagate — is the exception analysis's question.
            case TryExpr tried: return CheckTry(tried, scope, expected);
            // An attribute is not an expression: it describes the declaration it precedes and has
            // no value. Reporting that rather than silently yielding Error is the difference
            // between "does not work" and "does not work unnoticed".
            case AtIdentifierExpr at:
                return Report(at.Span, "LYR-SEM0053",
                    $"'{at.Name}' is not an expression — an attribute stands before a declaration");

            default: return LyrType.Error;
        }
    }

    /// <summary>
    /// The type of a global being read, and the place where "used before it is initialized" shows.
    ///
    /// <para>Globals are filled module by module in IMPORT order — every module after the ones it
    /// imports — and in declaration order within a module; reading a later one would see a null
    /// value nobody wrote. Go sorts the same way and refuses cycles, and so does this language —
    /// an import cycle is <c>LYR-RES0005</c> before the question ever arises.</para>
    ///
    /// <para>Only INSIDE an initializer is this an error. From a function body every global is
    /// readable wherever it stands, because the init phase is long over by then.</para>
    /// </summary>
    private LyrType TypeOfGlobalReference(GlobalSymbol symbol, Span span)
    {
        if (IsConstant(symbol)) return TypeOfConstant(symbol, span);
        if (_inConst > 0)
            return Report(span, "LYR-SEM0241",
                $"a 'const' reads no '{(symbol.Declaration is StaticBindingDecl ? "static let" : "let")}' — "
                + $"'{symbol.Name}' is set when the program starts; declare it 'const'");
        if (_globals.TryGetValue(symbol, out var type)) return type;
        // a module attached from an earlier check settled its globals there, in the parent's table
        if (_result.TypeOfGlobal(symbol) is { IsError: false } attached) return attached;
        if (!_inGlobalInitializer) return LyrType.Error;

        return Report(span, "LYR-SEM0057",
            $"'{symbol.Name}' is used before it is initialized; globals are initialized module by "
            + "module in import order and in declaration order within a module, so an initializer "
            + "may read what its own module declared earlier and anything from a module it "
            + "imports");
    }

    /// <summary>
    /// A tuple literal (03 §1.3). Where the position expects a tuple of its
    /// length, each element stands where its element type is expected — the place a binding's
    /// value or an argument stands at: <c>return (0, null);</c> against <c>(int, ?int)</c>,
    /// <c>(1, [])</c> against <c>(int, int[])</c>, <c>(.Red, 1)</c>. The literal then HAS the
    /// type that was asked for, and the lowering builds each element as its element type. An
    /// element that does not fit is the element's error, as a field's value is.
    ///
    /// <para>Until then the elements were typed alone: <c>(0, null)</c> was a
    /// <c>(int, null)</c>, which no tuple type takes, and <c>(1, [])</c> a tuple with the empty
    /// array's error type in it — which silenced the mismatch and reached the lowering
    /// (<c>LYR-ICE0001</c>).</para>
    ///
    /// <para>The LITERAL's elements, not a tuple's: <c>let b: (int, ?int) = a;</c> with an
    /// <c>a: (int, int)</c> converts nothing — a tuple is one value of its type.</para>
    /// </summary>
    private LyrType CheckTupleLiteral(TupleLitExpr tuple, SymbolTable scope, LyrType? expected)
    {
        var asked = (expected is Optional { Inner: var inner } ? inner : expected) as TupleOf;
        if (asked is null || asked.Elements.Length != tuple.Elements.Length)
            return new TupleOf(tuple.Elements.Select(e => CheckExpr(e, scope)).ToArray());
        for (var i = 0; i < tuple.Elements.Length; i++)
        {
            var element = tuple.Elements[i];
            CheckAssignable(element, CheckExpr(element, scope, asked.Elements[i]), asked.Elements[i], element.Span);
        }
        return asked;
    }

    private LyrType CheckIdentifier(IdentifierExpr id, SymbolTable scope, LyrType? expected = null)
    {
        // a name a 'quote' wrote is the macro's module's, not the site's
        if (id.QuotedFrom is { } from && HomeScope(from) is { } home) scope = home;
        // A name that means SEVERAL functions, standing where a value is wanted rather than in
        // callee position. Nothing about the expression chooses, so the expected type has to: a
        // parameter of type 'fn(int) -> string' picks the overload with that shape, and without
        // one there is nothing to pick by.
        if (BareMember(id, scope, called: false) is { } refused) return refused;

        if (scope.Overloads(id.Name) is { Count: > 1 } overloads)
        {
            if (ChooseByExpected(id.Span, id.Name, overloads, FnTypeOf, expected) is not { } chosen)
                return LyrType.Error;
            _result.BindRef(id, chosen);
            return BareChoice(id, chosen, scope, called: false) ?? FnTypeOf(chosen);
        }

        var sym = NameOf(id, scope); // 'Ordering.Less' through the prelude; 'debugArray(xs)', the compiler's, through std.core
        if (sym is null)
            return Report(id.Span, "LYR-SEM0002", $"unknown identifier '{id.Name}'",
                CoreImport(id.Name) ?? PrintImport(id.Name) ?? NameSuggestion.Note(id.Name, NamesIn(scope, typesOnly: false), id.Span));
        _result.BindRef(id, sym);
        if (_narrowed.TryGetValue(sym, out var narrowed)) return narrowed; // ?T is T inside the narrowed region
        // A selective import (import std.io.console { println }) binds to a shell; the target is what
        // gets typed. Without this every stdlib call falls into the error branch and is skipped
        // silently, leaving the signature from the .lyr file without effect.
        if (sym is ImportBindingSymbol binding) sym = binding.Target;
        return sym switch
        {
            ParameterSymbol p => p.Type,
            LocalSymbol l => l.Type,
            GlobalSymbol g => TypeOfGlobalReference(g, id.Span),

            // A GENERIC function is not a function value (§8.1): fn values are monomorphic, and
            // an unsubstituted 'fn(T) -> T' fits no function type — it used to flow anyway and
            // explode at the use with a cascade about a 'T' nobody wrote. Callee position never
            // reaches this arm: CheckTargetOfCall short-circuits it, the way it already does for
            // an overload set.
            FunctionSymbol { Generics.Length: > 0 } gf => Report(id.Span, "LYR-SEM0052",
                $"generic function '{gf.Name}' is not a value — a function value is monomorphic; "
                + "call it, or write a lambda that calls it"),
            FunctionSymbol f => FnTypeOf(f),

            // A type or module name is not a value. As a member TARGET it is legitimate all the same,
            // so no immediate error here; CheckExpr reports it where a value is needed.
            TypeSymbol ts => TypeAsNonValue(ts, id.Span),
            GenericParamSymbol { ValueType: not null } => LyrType.Int,
            GenericParamSymbol gp => new NonValueType(gp, "type parameter"),
            ModuleSymbol ms => new NonValueType(ms, "module"),

            // ExternalSymbol: the module could not be found and was reported as LYR-RES0003, so Error
            // is the correct poison here. A field and a variant do not come this far: BareMember
            // has refused them.
            _ => LyrType.Error
        };
    }

    /// <summary>
    /// The one of several functions a value means: the one whose type is the function type this
    /// position expects, an optional's among them, since a function value stands as a <c>?fn(…)</c>.
    /// None, or nothing to choose by, is <c>LYR-SEM0089</c> with what there is to choose from.
    /// </summary>
    private FunctionSymbol? ChooseByExpected(Span span, string name, IReadOnlyList<FunctionSymbol> set,
        Func<FunctionSymbol, LyrType> typeOf, LyrType? expected)
    {
        var wanted = (expected is Optional held ? held.Inner : expected) as FnType;
        var matching = wanted is null
            ? []
            : set.Where(f => typeOf(f) is FnType given && FitsFunctionType(given, wanted)).ToArray();
        if (matching.Length == 1) return matching[0];
        _de.Report("LYR-SEM0089", Severity.Error, span,
            $"'{name}' names {set.Count} functions, and "
            + (wanted is null
                ? "nothing here says which — a call chooses by its arguments, a value by "
                  + "the type it is wanted as"
                : $"none of them is a '{TypeFacts.Display(wanted)}'"),
            set.Select(f => new DiagnosticNote(f.Declaration?.Span ?? default,
                $"this one is a '{TypeFacts.Display(typeOf(f))}'")).ToArray());
        return null;
    }

    // --- a member's bare name ---

    /// <summary>
    /// A member named bare where nothing gives it a receiver.
    /// Between a type's braces the names of its members are in scope, and a static one
    /// is reached by its name alone. A field or a method that is not static belongs to an
    /// instance and is written through it — <c>this.label</c>, <c>this.size()</c> —, a variant
    /// through its type, as in a pattern (<c>LYR-SEM0111</c>). The bare name is refused here,
    /// once and with what to write.
    ///
    /// <para>It used to be accepted without a word: a field was typed as the error type, which
    /// silences everything after it, a method as its function type without the receiver — and
    /// the lowering met a reference it had no word for (<c>LYR-ICE0002</c>), an error type
    /// (<c>LYR-ICE0001</c>) or a call one argument short (malformed IR). In a method of a
    /// generic type that no instance asked for, nothing was said at all.</para>
    ///
    /// <para>Of a static and a method of one name the call's count chooses first (08 §1.2):
    /// such a set is left to the choice, and <see cref="BareChoice"/> asks again for what was
    /// chosen.</para>
    /// </summary>
    /// <returns>The error type when the name was refused, <c>null</c> when it is no such name.</returns>
    private LyrType? BareMember(IdentifierExpr id, SymbolTable scope, bool called)
    {
        if (_compilerWritten.Contains(id)) return null;
        for (var holder = scope; holder is not null; holder = holder.Parent)
        {
            if (holder.LookupLocal(id.Name) is not { } found) continue;
            return found switch
            {
                FieldSymbol or EnumVariantSymbol when TypeBodyOf(holder) is { } owner
                    => RefuseBare(id, found, owner, called, holder),
                FunctionSymbol when holder.OverloadsLocal(id.Name) is { Count: > 0 } set
                                    && set.All(f => !f.IsStatic) && MethodOwner(set[0], holder) is { } owner
                    => RefuseBare(id, set[0], owner, called, holder),
                _ => null,
            };
        }
        return null;
    }

    /// <summary>The same question for the function a count or an expected type chose among
    /// several of one name.</summary>
    private LyrType? BareChoice(IdentifierExpr id, FunctionSymbol chosen, SymbolTable scope, bool called)
    {
        if (chosen.IsStatic || _compilerWritten.Contains(id)) return null;
        for (var holder = scope; holder is not null; holder = holder.Parent)
            if (holder.LookupLocal(id.Name) is not null)
                return MethodOwner(chosen, holder) is { } owner ? RefuseBare(id, chosen, owner, called, holder) : null;
        return null;
    }

    /// <summary>The bare names refused: a call whose callee is one chooses no function of the
    /// name after it.</summary>
    private readonly HashSet<Node> _bareRefused = new(ReferenceEqualityComparer.Instance);

    private LyrType RefuseBare(IdentifierExpr id, Symbol member, string owner, bool called, SymbolTable holder)
    {
        _result.BindRef(id, member);
        _bareRefused.Add(id);

        var name = id.Name;
        if (member is EnumVariantSymbol)
            return Report(id.Span, "LYR-SEM0055",
                $"'{name}' is a variant of {owner} — a variant is written '.{name}' or '{owner[1..^1]}.{name}'");

        var what = member is FieldSymbol ? "a field" : "a method";
        var how = _currentThis is null
            ? member is FieldSymbol
                ? "there is no 'this' here"
                : $"there is no 'this' here: call it on a value, or declare it 'static fn {name}(…)'"
            : called ? $"call it as 'this.{name}(…)'"
            : member is FieldSymbol ? $"write 'this.{name}'"
            : $"as a value it is 'this.{name}'";
        // where there is a 'this', writing it is the whole repair; a name that was meant for something else
        // (a local mistyped) is why a reader confirms it
        DiagnosticNote? receiver = _currentThis is not null && (called || member is FieldSymbol) && id.Span.File.IsValid
            ? DiagnosticNote.Suggest($"write 'this.{name}'", new Replacement(new Span(id.Span.File, id.Span.Start, id.Span.Start), "this.", Applicability.NeedsReview))
            : null;
        // A function imported under the name is what a bare call most likely means: the method
        // hides it here, and another name, or its module's, reaches it.
        if (member is FunctionSymbol && HiddenImport(name, holder) is { } module)
        {
            _de.Report("LYR-SEM0055", Severity.Error, id.Span,
                $"'{name}' is {what} of {owner} here, which hides the function imported from '{module}' — "
                + $"import that under another name, or call it through its module",
                DiagnosticNote.Help($"'import {module} {{ {name} as other{char.ToUpperInvariant(name[0])}{name[1..]} }};', or 'import {module};' "
                    + $"and '{module[(module.LastIndexOf('.') + 1)..]}.{name}(…)'"),
                receiver ?? DiagnosticNote.Help(how));
            return LyrType.Error;
        }
        return Report(id.Span, "LYR-SEM0055", $"'{name}' is {what} of {owner} and needs a receiver — {how}", receiver);
    }

    /// <summary>The module of a function an import binds by <paramref name="name"/> outside
    /// <paramref name="holder"/>.</summary>
    private string? HiddenImport(string name, SymbolTable holder)
    {
        for (var outer = holder.Parent; outer is not null; outer = outer.Parent)
            if (outer.LookupLocal(name) is ImportBindingSymbol { Target: FunctionSymbol target })
                return _comp.Modules.FirstOrDefault(m => _comp.AstOf(m).Span.File == target.Declaration?.Span.File)?.FullName;
        return null;
    }

    /// <summary>The type a method found bare belongs to, as a diagnostic names it — the type
    /// whose body or whose block holds it; <c>null</c> for a function of a module.</summary>
    private string? MethodOwner(FunctionSymbol method, SymbolTable holder) =>
        _comp.Extensions.BlockOf(method) is { } block
            ? block.Target is { } target ? $"'{target.Name}'" : "the block's type"
            : TypeBodyOf(holder);

    /// <summary>The tables that hold a type's own members, with the type's name in quotes.</summary>
    private Dictionary<SymbolTable, string>? _typeBodies;

    /// <summary>The type whose body <paramref name="table"/> is, as a diagnostic names it;
    /// <c>null</c> for a module's table, a block's and a body's own scopes.</summary>
    private string? TypeBodyOf(SymbolTable table)
    {
        if (_typeBodies is null)
        {
            _typeBodies = new Dictionary<SymbolTable, string>(ReferenceEqualityComparer.Instance);
            foreach (var module in _comp.Modules)
                foreach (var type in module.Members.Symbols.OfType<TypeSymbol>())
                    _typeBodies[type.Members] = $"'{type.Name}'";
        }
        return _typeBodies.GetValueOrDefault(table);
    }

    /// <summary>
    /// Where a call's bare callee is looked up, when that is not the call's own scope: in a call
    /// a field counts only if it can be called. <c>label()</c> beside a
    /// field <c>label: string</c> means the function outside, so a field <c>size</c> or
    /// <c>name</c> closes no function of that name to its type's methods. A local and a
    /// parameter hide whole, as everywhere; a field that holds a function is what the call
    /// means, and so is one that may hold one (<c>?fn() -&gt; int</c> — it says itself that it is
    /// not called before it is unwrapped).
    /// </summary>
    /// <returns>The field passed, the type's body it stands in and the scope the lookup goes on
    /// in — an empty one where the name is nobody else's; <c>null</c> when no field is passed.</returns>
    private (FieldSymbol Passed, SymbolTable Body, SymbolTable Outward)? PastAField(IdentifierExpr callee, SymbolTable scope)
    {
        if (_compilerWritten.Contains(callee)) return null;
        (FieldSymbol Field, SymbolTable Body)? passed = null;
        for (var holder = scope; holder is not null; holder = holder.Parent)
        {
            if (holder.LookupLocal(callee.Name) is not { } found) continue;
            if (found is FieldSymbol field && !CanBeCalled(FieldType(field)))
            {
                passed ??= (field, holder);
                continue;
            }
            return passed is { } before ? (before.Field, before.Body, holder) : null;
        }
        return passed is { } alone ? (alone.Field, alone.Body, Nowhere) : null;
    }

    private static readonly SymbolTable Nowhere = new();

    private static bool CanBeCalled(LyrType type) =>
        type is FnType or Optional { Inner: FnType } || type.IsError;

    private FnType FnTypeOf(FunctionSymbol f)
    {
        // In a default set in place for a conformer 'Self' is the conformer — in the
        // default's body. A member's signature resolved here names ITS interface's Self, which the
        // caller substitutes with the receiver: an 'equals(o: Self)' asked of a field's type 'T'
        // takes a 'T', not the conformer.
        var savedSelf = _selfAs;
        _selfAs = null;
        try { return FnTypeOfInner(f); }
        finally { _selfAs = savedSelf; }
    }

    private FnType FnTypeOfInner(FunctionSymbol f)
    {
        var fn = (FunctionDecl)f.Declaration!;
        // a constraint only goes on as the error type, said where the declaration is checked
        var ps = fn.Parameters.Select(p => ValueTypeAt(ResolveType(p.Type, _comp.Builtins), null)).ToArray();
        // 'never' is a return type like any other: 'panic', 'unreachable' and 'todo' say it
        // in their declarations, and so may any function.
        var ret = fn.ReturnType is not null ? ValueTypeAt(ResolveType(fn.ReturnType, _comp.Builtins), null) : LyrType.Void;
        // 'mut' at this return type is no way out where what is returned is a view some other
        // declaration says only reads: the type is not offered as a place for it
        if (ret is SliceOf { ReadOnly: true } view && ReturnsFromAMember(fn.Body)) ret = view with { Written = null };
        return new FnType(ps, CoroutineThrowsOf(fn, ret, _comp.Builtins)) { Throws = DeclaredThrowsOf(fn), Places = PlacesOf(fn), Kept = KeptOf(fn) };
    }

    private static bool[] KeptOf(FunctionDecl fn) =>
        fn.Parameters.Any(p => p.IsKept) ? fn.Parameters.Select(p => p.IsKept).ToArray() : [];

    /// <summary>Which of a declaration's parameters take a place; empty when none does.</summary>
    private static bool[] PlacesOf(FunctionDecl fn) =>
        fn.Parameters.Any(p => p.IsPlace) ? fn.Parameters.Select(p => p.IsPlace).ToArray() : [];

    /// <summary>
    /// Where a coroutine function's <c>throws</c> clause belongs: on the COROUTINE it returns.
    ///
    /// <para><c>fn gen(): Coroutine&lt;int&gt; throws Exception</c> has one clause and it has always
    /// described one thing — that pulling this coroutine may throw. The call cannot: it runs no
    /// body, it builds a suspended frame. Until 3.0 the clause was checked at the call anyway,
    /// which is why the demand appeared to follow the local variable and vanished at the first
    /// field or optional (#73).</para>
    ///
    /// <para>Only when the return type IS a coroutine. A function returning <c>?Coroutine&lt;T&gt;</c>
    /// is not a coroutine function — it cannot yield — so its clause stays its own.</para>
    /// </summary>
    private LyrType CoroutineThrowsOf(FunctionDecl fn, LyrType declared, SymbolTable scope) =>
        fn.Throws is { } clause && declared is CoroutineOf { Throws.Length: 0 } co && CoroutineShape.IsCoroutine(fn)
            // A coroutine's type carries its pulls' set as the clause writes it: several stay
            // several, as a function's do.
            ? co with { Throws = clause.Types.Length == 0 ? ThrownTypeOf(null, scope) is { } any ? [any] : [] : ResolveThrownSet(clause, scope) }
            : declared;

    /// <summary>What a <c>throws</c> names: the written type, or <c>std.core</c>'s <c>Error</c>
    /// when it names none — the "anything" the typeless clause means.</summary>
    private LyrType? ThrownTypeOf(TypeNode? written, SymbolTable scope) =>
        written is null
            ? _error is { } any ? new NamedRef(any) : null
            : ResolveType(written, scope);

    /// <summary>
    /// <c>x as T</c>: numeric to numeric through an opcode, everything else through <c>Into</c>.
    /// </summary>
    /// <remarks>
    /// <para>The numeric branch stands FIRST and is not overridable: <c>1 as float</c> never
    /// desugars, whatever conformances exist. Beyond it, the cast is a conversion the operand's type
    /// declared — <c>x as T</c> is <c>x.into()</c> where the type conforms to <c>Into&lt;T&gt;</c>,
    /// checked and stored exactly as the operators are.</para>
    ///
    /// <para>Explicit only, by decision: an implicit conversion is a second, invisible mechanism
    /// beside the visible one. And ONE target per type — <c>into</c> is a member name, and a type
    /// has one member of a name; the second conversion is an ordinary named method.</para>
    /// </remarks>
    /// <summary>The types a test resolved, for the narrowing: the test stands in a condition,
    /// and the facts are read off the condition without a scope.</summary>
    private readonly Dictionary<TypeTestExpr, LyrType> _typeTests = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// <c>x is T</c>: the operand is an interface value — on anything else the static
    /// type answers already (<c>LYR-SEM0131</c>) — and <c>T</c> a struct, class, enum, built-in
    /// type (Lyric 5) or an interface a value can have. A type parameter is no test: dynamic
    /// typing takes <c>Any</c>.
    /// </summary>
    private LyrType CheckTypeTest(TypeTestExpr t, SymbolTable scope)
    {
        // 'e is v': is 'e' the variant the round names? In the body checked once, nothing yet.
        if (t.Type is NamedType { Path: [var variantName], TypeArguments.Length: 0 } && scope.Lookup(variantName) is LocalSymbol roundVariable
            && (_result.KnownVariantOf(roundVariable) is not null || _metaPendingEver.Contains(roundVariable)))
        {
            var tested = CheckExpr(t.Operand, scope);
            if (_result.KnownVariantOf(roundVariable) is not { } variant) return LyrType.Bool;
            if (!tested.IsError && !LyrType.Equal(tested, _roundOwner[roundVariable]))
                return Report(t.Operand.Span, "LYR-SEM0185", $"'{variantName}' holds a variant of '{TypeFacts.Display(_roundOwner[roundVariable])}', and this is '{TypeFacts.Display(tested)}'");
            _result.SetVariantTest(t, variant);
            return LyrType.Bool;
        }
        var op = CheckExpr(t.Operand, scope);
        var target = ResolveType(t.Type, scope);
        if (op.IsError || target.IsError) return LyrType.Bool;
        if (TypeFacts.SymbolOf(op) is not { Kind: TypeSymbolKind.Interface })
        {
            _de.Report("LYR-SEM0131", Severity.Error, t.Span,
                $"'is' asks an interface value what it holds; a '{TypeFacts.Display(op)}' is known already"
                + (op is Optional ? " — test for null first, then the value" : ""));
            return LyrType.Bool;
        }
        if (CheckTestTarget(target, t.Type.Span)) _typeTests[t] = target;
        return LyrType.Bool;
    }

    /// <summary>
    /// For each interface a type test asks about, the conformances a blanket's or a shape's block
    /// gives it, recorded for every type an expression of the program has (05 §9 rule 2): a value
    /// that reaches an interface value has such a type, and the lowering builds the rows the test
    /// reads. Asked here because nothing else asks — a test on an <c>Any</c> knows no type.
    /// </summary>
    private void RecordAskedConformances()
    {
        if (_result.AskedInterfaces.Count == 0) return;
        var asked = _result.AskedInterfaces.ToArray();
        // the types of the modules this run checks against every interface asked; the types of the others only against the
        // interfaces a module of this run asked, since what they were asked of the rest is answered already
        AskConformances(_result.ExpressionTypesIn(_scope), asked);
        if (_scope is not null)
            AskConformances(_result.ExpressionTypesOutside(_scope), _result.AskedInterfaces.AskedBy(_scope.Select(m => m.FullName).ToHashSet(StringComparer.Ordinal)).ToArray());
    }

    private void AskConformances(IEnumerable<(ModuleSymbol? Module, LyrType Type)> types, IReadOnlyList<LyrType> asked)
    {
        if (asked.Count == 0) return;
        var byName = new Dictionary<string, List<LyrType>>(StringComparer.Ordinal);
        var held = new List<(ModuleSymbol? Module, LyrType Type)>();
        foreach (var (module, type) in types)
        {
            if (!(TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                  || BoxesAsBuiltin(type))
                || MentionsTypeParam(type) || ContainsError(type)) continue;
            var shown = TypeFacts.Display(type);
            if (!byName.TryGetValue(shown, out var same)) byName[shown] = same = new List<LyrType>();
            if (same.Any(known => LyrType.Equal(known, type))) continue;
            same.Add(type);
            held.Add((module, type));
        }
        // each answer is the asker's whose expression has the type: the module a recheck of it asks again
        using (_de.Mute())
            foreach (var ask in asked)
                if (TypeFacts.SymbolOf(ask) is { } iface)
                    foreach (var (module, type) in held)
                    {
                        _result.Writing = module;
                        Satisfies(type, iface, ask);
                    }
        _result.Writing = null;
    }

    /// <summary>What a value behind an interface can be: a struct, a class, an enum, a built-in
    /// type in Lyric 5, or an interface that is a value type itself.</summary>
    private bool CheckTestTarget(LyrType target, Span span)
    {
        // an interface asked about: the conformances blocks give it are recorded for every type a
        // value of the program has (RecordAskedConformances)
        if (TypeFacts.KindOf(target) == TypeSymbolKind.Interface)
            _result.AskedInterfaces.AddDistinct(known => LyrType.Equal(known, target), target);
        switch (target)
        {
            case TypeParamType tp:
                _de.Report("LYR-SEM0131", Severity.Error, span,
                    $"no type test on the type parameter '{tp.Param.Name}': a value of 'Any' is what a dynamic test takes");
                return false;
            case NamedRef { Symbol.Kind: TypeSymbolKind.Interface } or GenericInstance { Definition.Kind: TypeSymbolKind.Interface }:
                if (!ValueUsable(TypeFacts.SymbolOf(target)!, out var reason, target))
                {
                    _de.Report("LYR-SEM0126", Severity.Error, span,
                        $"'{TypeFacts.Display(target)}' is a constraint, not a type for a value: {reason}");
                    return false;
                }
                return true;
            case NamedRef { Symbol.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }
                or GenericInstance { Definition.Kind: TypeSymbolKind.Struct or TypeSymbolKind.Class or TypeSymbolKind.Enum }:
                return true;
            // A built-in's value lies behind an interface in a box of its own, whose
            // descriptor names the type: the test is exact — an 'int8' is no 'int', nothing widens
            // (05 §9 rule 3), and an alias is the type it names.
            case var builtin when BoxesAsBuiltin(builtin):
                return true;
            default:
                _de.Report("LYR-SEM0131", Severity.Error, span,
                    $"'{TypeFacts.Display(target)}' is never behind an interface value — only a struct, a class, an enum"
                    + ", a built-in type or an interface is");
                return false;
        }
    }

    private LyrType CheckCast(CastExpr c, SymbolTable scope)
    {
        var op = CheckExpr(c.Operand, scope);
        var target = ResolveType(c.Type, scope);
        if (op.IsError || target.IsError) return target;

        // 'as' between numbers always succeeds and is bit-near: a narrowing wraps, a
        // float to an integer saturates and NaN gives 0, an integer to a float rounds. A 'char'
        // meets only 'uint32' — outward freely, inward with a check of the scalar value at
        // runtime — and 'bool' meets no number at all: neither is a number, and a cast
        // that made one would be the arithmetic the type exists to refuse.
        if (TypeFacts.IsNumeric(op) && TypeFacts.IsNumeric(target)) return target;
        if (TypeFacts.IsChar(op) != TypeFacts.IsChar(target)
            && (op is PrimitiveType { Kind: PrimitiveKind.Uint32 } || target is PrimitiveType { Kind: PrimitiveKind.Uint32 }))
            return target;
        if (TypeFacts.IsChar(op) && TypeFacts.IsNumeric(target) || TypeFacts.IsNumeric(op) && TypeFacts.IsChar(target))
        {
            _de.Report("LYR-SEM0006", Severity.Error, c.Span,
                $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — a 'char' "
                + "converts to and from 'uint32' only, its scalar value; go through 'as uint32'");
            return target;
        }
        if (TypeFacts.IsBool(op) && (TypeFacts.IsNumeric(target) || TypeFacts.IsChar(target))
            || TypeFacts.IsBool(target) && (TypeFacts.IsNumeric(op) || TypeFacts.IsChar(op)))
        {
            _de.Report("LYR-SEM0006", Severity.Error, c.Span,
                $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — 'bool' is "
                + "not a number; write the test or the choice out ('x != 0', 'if (b) 1 else 0')");
            return target;
        }

        // a 'bits' value and the integer it is stored in are one another's bits
        if (BitsBacking(op) is { } stored && stored.Equals(target)
            || BitsBacking(target) is { } into && into.Equals(op))
            return target;

        // '*T' as '*mut T': no conversion, the program's word that the memory may be written.
        if (PointerTypes.Unlocks(op, target))
        {
            for (var i = 0; i < _unsafeOperations.Count; i++) _unsafeOperations[i]++;
            if (_unsafeDepth == 0)
                _de.Report("LYR-SEM0233", Severity.Error, c.Span,
                    $"'as {TypeFacts.Display(target)}' lets memory be written that '{TypeFacts.Display(op)}' only reads, "
                    + "which the compiler cannot check: cast in an 'unsafe { … }' block");
            return target;
        }

        if (PointerTypes.TryRead(op is Optional from ? from.Inner : op, out _, out _)
            && PointerTypes.TryRead(target is Optional to ? to.Inner : target, out _, out _))
            return Report(c.Span, "LYR-SEM0006",
                $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — 'as' only makes a '*T' into "
                + "a '*mut T'; another pointee is 'cast<U>()' in an 'unsafe { … }' block");

        // 'as' converts numbers only (03 §1.4); a conversion is a method.
        return Report(c.Span, "LYR-SEM0006",
            $"cannot cast '{TypeFacts.Display(op)}' to '{TypeFacts.Display(target)}' — 'as' converts numbers only; "
            + $"a conversion is a method: '{TypeFacts.Display(target)}.from(v)' or 'v.into()', through a "
            + $"'From<{TypeFacts.Display(op)}>' of '{TypeFacts.Display(target)}'");
    }

    /// <summary>
    /// A hole whose value is not a scalar renders through <c>Display</c> (§6.6): <c>{p}</c> means
    /// <c>{p.show()}</c> when the type conforms, and the call is recorded as what the hole means —
    /// the same seam the operators and <c>as</c> use, so the lowering sees an ordinary method call.
    ///
    /// <para>A format specifier on such a hole is refused: <c>Display</c> has no spec language, and
    /// silently ignoring one would be the classic "it printed, but not what I asked for". What does
    /// not conform stays the error it was, with the conformance named instead of the converter.</para>
    /// </summary>
    private CallExpr? DisplayPiece(InterpHole hole, LyrType type, Func<Expr> output) =>
        // Through 'showTo' into the builder: no string of its own.
        RendersInAHole(hole, type) ? Piece("fstringShown", hole.Span, output(), hole.Expr) : null;

    /// <summary>The form that renders a value through <c>Debug</c>, where it has that and no
    /// <c>Display</c>.</summary>
    private DiagnosticNote[] DebugForm(InterpHole hole, LyrType type)
    {
        if (hole.FormatSpec is not null || _debug is not { } debug || !(CanConform(type) || IsShape(type))
            || !Satisfies(type, debug, new NamedRef(debug)) || !hole.Expr.Span.File.IsValid)
            return [];
        var end = new Span(hole.Expr.Span.File, hole.Expr.Span.End, hole.Expr.Span.End);
        return [DiagnosticNote.Suggest($"'{TypeFacts.Display(type)}' has 'Debug', which ':?' renders it by",
            new Replacement(end, ":?", Applicability.NeedsReview))];
    }

    /// <summary>Whether a value that is no scalar renders in a hole — through <c>Display</c>, and
    /// without a spec, which <c>Display</c> does not read — else refused, the conformance named.</summary>
    private bool RendersInAHole(InterpHole hole, LyrType type)
    {
        // An interface VALUE renders through its vtable when the interface reaches Display —
        // 'd.show()' on a 'd: Display' is a dispatch, not a conformance question.
        var conforms = _display is { } display
                       && (type is NamedRef { Symbol.Kind: TypeSymbolKind.Interface } iface
                           ? Conformance.WithParents(iface.Symbol, _binding).Any(i => ReferenceEquals(i, display))
                           : (CanConform(type) || IsShape(type)) && Satisfies(type, display, new NamedRef(display)));
        if (!conforms)
        {
            _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span,
                $"'{TypeFacts.Display(type)}' does not render in an f-string — a value renders "
                + "through 'Display': give the type the conformance ':: [Display]' with a "
                + "'fn show(): string', or narrow and convert it explicitly", DebugForm(hole, type));
            return false;
        }
        if (hole.FormatSpec is { } spec)
        {
            _de.Report("LYR-SEM0006", Severity.Error, hole.Span,
                $"a format specifier ':{spec}' does not apply to '{TypeFacts.Display(type)}' — "
                + "'Display' renders one way; format the text 'show()' answers instead");
            return false;
        }
        return true;
    }

    /// <summary>
    /// A hole with a format (spec 12 §2): the spec read and checked against what the
    /// value is (<c>LYR-SEM0164</c>), then the hole IS a call of std.core's, written by the compiler
    /// as an operator's helper is — <c>formatted</c> for a <c>Format</c> type (the scalars, checked
    /// here; another type reads its own specs), <c>padded</c> for another <c>Display</c> type,
    /// <c>debugged</c> under <c>?</c>.
    /// </summary>
    private CallExpr? FormattedPiece(InterpHole hole, LyrType type, TypeSymbol format, Func<Expr> output)
    {
        var text = hole.FormatSpec!;
        var spec = FormatSpec.Read(text, out var malformed);
        string helper;
        string? misfit = null;
        if (spec is { Type: '?' })
        {
            // Every scalar has its Debug in std.core.
            if (type is not PrimitiveType && (_debug is not { } debug || !RendersThrough(type, debug)))
            {
                _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span,
                    $"'{TypeFacts.Display(type)}' has no 'Debug' for '?' to render through");
                return null;
            }
            helper = "fstringDebugged";
            misfit = spec.MisfitForPadding("'?'");
        }
        else if (type is not PrimitiveType && RendersThrough(type, format))
            helper = "fstringFormatted"; // formats of its own: the type reads the spec as written
        else if (spec is null)
        {
            _de.Report("LYR-SEM0164", Severity.Error, hole.Span, $"':{text}' is no format: {malformed}");
            return null;
        }
        else if (type is PrimitiveType primitive)
        {
            helper = "fstringFormatted";
            misfit = TypeFacts.IsInteger(type) ? spec.MisfitForInteger()
                : TypeFacts.IsFloat(type) ? spec.MisfitForFloat()
                : primitive.Kind is PrimitiveKind.String ? spec.MisfitForString()
                : spec.MisfitForPadding($"'{TypeFacts.Display(type)}'");
        }
        else if (_display is { } display && RendersThrough(type, display))
        {
            helper = "fstringPadded";
            misfit = spec.MisfitForPadding($"'{TypeFacts.Display(type)}', a 'Display' type,");
        }
        else
        {
            _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span,
                $"'{TypeFacts.Display(type)}' does not render in an f-string — a value renders "
                + "through 'Display': give the type the conformance ':: [Display]' with a "
                + "'fn show(): string', or narrow and convert it explicitly", DebugForm(hole, type));
            return null;
        }

        if (misfit is not null)
        {
            _de.Report("LYR-SEM0164", Severity.Error, hole.Span, $"':{text}' does not apply here — {misfit}");
            return null;
        }

        return Piece(helper, hole.Span, output(), hole.Expr, new StringLiteralExpr(text, hole.Span));
    }

    /// <summary>
    /// An f-string: one builder for the whole text, sized for it, each piece
    /// appended in order, the text taken — no string per piece and no chain of concatenations. The
    /// pieces are calls of std.core's <c>fstring…</c> helpers, written by the compiler and checked
    /// as written — a scalar through its own writer (its <c>show()</c> is an f-string itself, so
    /// never through <c>Display</c>), another type through <c>showTo</c>, a hole with a spec through
    /// <c>format</c> or the padding —, recorded for the lowering with the builder's local, as a
    /// <c>for</c> records its <c>$iterator</c>. A text without a hole stays a constant.
    /// </summary>
    private LyrType CheckInterpolation(InterpolatedStringExpr fs, SymbolTable scope)
    {
        var errors = _de.ErrorCount;
        var holes = new List<LyrType>();
        foreach (var seg in fs.Segments)
            if (seg is InterpHole h) holes.Add(CheckExpr(h.Expr, scope));
        if (holes.Count == 0) return LyrType.String;
        // Without a library there is no builder: the lowering says what is missing (LYR-SEM0195).
        if (CoreMember("fstringStart", internals: true) is null) return LyrType.String;

        var span = fs.Span;
        // Twenty bytes a hole: what an integer's digits reserve, so a text of numbers is built
        // without the builder growing; a longer piece grows it, as any append does.
        var room = fs.Segments.OfType<InterpText>().Sum(text => text.Text.Length) + 20 * holes.Count;
        var start = Piece("fstringStart", span, new IntLiteralExpr((ulong)room, null, span));
        var builderType = CheckExpr(start, scope);
        if (builderType.IsError) return LyrType.String;
        var builder = new LocalSymbol("$fstring", builderType, true, fs);
        var inner = new SymbolTable(scope);
        inner.TryDeclare(builder);
        // The builder by its reference: a class, written through it; no '&'.
        Expr Output() => new IdentifierExpr("$fstring", span);

        var pieces = new List<CallExpr>();
        var failed = new List<CallExpr>();
        var whole = true;
        var at = 0;
        foreach (var seg in fs.Segments)
        {
            CallExpr? piece = seg switch
            {
                // The parser decoded the text (InterpText.Value): braces folded, escapes resolved, a
                // multi-line f-string's indentation off.
                InterpText text when text.Value.Length > 0 => Piece("fstringText", text.Span, Output(),
                    new StringLiteralExpr(text.Value, text.Span)),
                InterpHole hole => HolePiece(hole, holes[at++], Output),
                _ => null,
            };
            if (piece is null)
            {
                if (seg is InterpHole) whole = false;
                continue;
            }
            // A piece checks its hole's expression a second time: muted, so what the hole reported
            // — an error it recovered from, a warning — is reported once.
            LyrType type;
            using (_de.Mute()) type = CheckExpr(piece, inner);
            if (!type.IsError) pieces.Add(piece);
            else
            {
                whole = false;
                failed.Add(piece);
            }
        }
        // A piece that failed where nothing was reported fails on its own account: said unmuted.
        if (_de.ErrorCount == errors)
            foreach (var piece in failed) CheckExpr(piece, inner);
        var finish = Piece("fstringEnd", span, new IdentifierExpr("$fstring", span));
        if (whole && !CheckExpr(finish, inner).IsError)
            _result.RecordInterpolation(fs, new TypeResult.InterpolationPlan(builder, start, pieces.ToArray(), finish));
        return LyrType.String;
    }

    /// <summary>What a hole appends: by its value's kind, through its spec, or refused.</summary>
    private CallExpr? HolePiece(InterpHole hole, LyrType type, Func<Expr> output)
    {
        if (type.IsError) return null;
        if (_coreFormat is { } format && hole.FormatSpec is not null) return FormattedPiece(hole, type, format, output);
        if (type is PrimitiveType primitive)
        {
            var writer = primitive.Kind switch
            {
                PrimitiveKind.String => "fstringText",
                PrimitiveKind.Bool => "fstringBool",
                PrimitiveKind.Char => "fstringChar",
                PrimitiveKind.Float => "fstringFloat",
                PrimitiveKind.Float32 => "fstringFloat32",
                PrimitiveKind.Uint or PrimitiveKind.Uint8 or PrimitiveKind.Uint16 or PrimitiveKind.Uint32 => "fstringUint",
                PrimitiveKind.Void => null,
                _ => "fstringInt",
            };
            if (writer is null)
            {
                _de.Report("LYR-SEM0006", Severity.Error, hole.Expr.Span, "'void' is no value and does not render in an f-string");
                return null;
            }
            return Piece(writer, hole.Span, output(), hole.Expr);
        }
        return DisplayPiece(hole, type, output);
    }

    /// <summary>A call of std.core's <paramref name="helper"/>, written by the compiler.</summary>
    private CallExpr Piece(string helper, Span span, params Expr[] arguments)
    {
        var function = new IdentifierExpr(helper, span);
        _compilerWritten.Add(function); // std.core's, whatever the program names so
        return new CallExpr(function, arguments, span);
    }

    /// <summary>Whether a value of <paramref name="type"/> renders through <paramref name="iface"/>:
    /// its conformance, or for an interface value its parents — the vtable dispatches.</summary>
    private bool RendersThrough(LyrType type, TypeSymbol iface) =>
        type is NamedRef { Symbol.Kind: TypeSymbolKind.Interface } value
            ? Conformance.WithParents(value.Symbol, _binding).Any(i => ReferenceEquals(i, iface))
            : (CanConform(type) || IsShape(type)) && Satisfies(type, iface, new NamedRef(iface));

    private LyrType CheckIndex(IndexExpr ix, SymbolTable scope)
    {
        var target = CheckExpr(ix.Target, scope);

        // 'xs[a..b]' takes a view: a Slice<T> of an array or of a view, sharing the
        // elements. The bounds are indices, '^n' among them, either left open.
        if (ix.Index is SliceRangeExpr range)
        {
            // A type that gives a view of itself (std.core's AsSlice<T>): the range of its view — 'list[a..b]' is
            // 'list.asSlice()[a..b]', its bounds checked against the view, which has the length.
            if (_coreAsSlice is { } asSlice && IndexesThrough(target, asSlice))
            {
                var view = new CallExpr(new MemberExpr(ix.Target, "asSlice", IsOptional: false, ix.Target.Span) { MemberSpan = default },
                    [], ix.Target.Span);
                var through = ix with { Target = view };
                var viewed = CheckExpr(through, scope);
                if (viewed.IsError) return LyrType.Error;
                _result.DesugarRangeThroughView(ix, through);
                return viewed;
            }
            if (range.Low is not null) CheckIndexValue(range.Low, target, scope);
            if (range.High is not null) CheckIndexValue(range.High, target, scope);
            return target switch
            {
                ArrayOf a => new SliceOf(a.Element),
                SliceOf s => s,
                InlineArrayOf ia => ViewOfInline(ix.Target, ia, ix.Span),
                // A string's bytes and a view's: a view, no copy, on character boundaries.
                StringViewType or PrimitiveType { Kind: PrimitiveKind.String } => LyrType.StringView,
                ErrorType => LyrType.Error,
                _ => Report(ix.Span, "LYR-SEM0007",
                    $"'{TypeFacts.Display(target)}' has no view to take — a range indexes an array, a 'Slice<T>', "
                    + "a string, a 'StringView' or a type that gives one ('AsSlice<T>' of std.core)"),
            };
        }

        // A string's index is the character that begins at the byte: built in as an
        // array's is — std.core's 'charAtByte' on a view, the index checked there, in range and
        // on a character's first byte.
        if (target is StringViewType or PrimitiveType { Kind: PrimitiveKind.String })
        {
            // From the end a byte is rarely where a character begins: '^n' bounds a range only.
            if (ix.Index is UnaryExpr { Operator: UnaryOp.FromEnd } fromEnd)
                return Report(fromEnd.Span, "LYR-SEM0114",
                    "a string's index is a byte counted from its start, where a character begins; "
                    + "'^n' stands as a bound of a range — 's[^n..]'");
            return DesugarToFreeCall(ix, "charAtByte", scope, ix.Target, ix.Index);
        }

        // A type's own index: 'x[k]' reads 'x.index(k)' through Index<K>.
        if (_coreIndex is { } index && IndexesThrough(target, index))
        {
            // '^n' is sugar for an array's, a view's or a string's length; a type's own 'index'
            // takes the argument as written, and '^n' has no value to pass it.
            if (ix.Index is UnaryExpr { Operator: UnaryOp.FromEnd } fromEnd)
                return FromEndOnOwnIndex(ix, fromEnd, target, scope);
            return DesugarIndex(ix, ix, "index", [ix.Index], scope);
        }

        if (PointerTypes.TryRead(target, out var pointee, out _))
            return CheckPointerIndex(ix, target, pointee, scope);

        CheckIndexValue(ix.Index, target, scope);
        return target switch
        {
            ArrayOf a => a.Element,
            SliceOf s => s.Element,
            InlineArrayOf ia => ia.Element,

            ErrorType => LyrType.Error,

            _ => Report(ix.Span, "LYR-SEM0007",
                $"'{TypeFacts.Display(target)}' is not indexable — 'x[k]' reads 'x.index(k)', through an "
                + $"'Index<K>' of '{TypeFacts.Display(target)}'")
        };
    }

    /// <summary><c>x[^n]</c> on a type with its own <c>index</c>: where it conforms to std.core's
    /// <c>Length</c>, <c>x.index(x.length() - n)</c> — the one <c>x</c> node in both calls, which
    /// the lowering evaluates once. Elsewhere refused where it is written, with the subtraction it
    /// stands for as the change — one to look at, since <c>x</c> is written twice there.</summary>
    private LyrType FromEndOnOwnIndex(IndexExpr ix, UnaryExpr fromEnd, LyrType target, SymbolTable scope)
    {
        if (_coreLength is { } length && IndexesThrough(target, length))
        {
            var count = new CallExpr(new MemberExpr(ix.Target, "length", IsOptional: false, fromEnd.Span) { MemberSpan = default },
                [], fromEnd.Span);
            var key = new BinaryExpr(count, BinaryOp.Sub, fromEnd.Operand, fromEnd.Span);
            return DesugarIndex(ix, ix, "index", [key], scope);
        }
        var n = CheckExpr(fromEnd.Operand, scope, LyrType.Int);
        if (!n.IsError) CheckAssignable(fromEnd.Operand, n, LyrType.Int, fromEnd.Operand.Span);
        _result.SetType(fromEnd, LyrType.Int);
        var written = $"{_comp.TextOf(ix.Target.Span)}.length() - {_comp.TextOf(fromEnd.Operand.Span)}";
        _de.Report(new Diagnostic("LYR-SEM0114", Severity.Error, fromEnd.Span,
            $"'{TypeFacts.Display(target)}' is indexed through its own 'index', which takes the index as written — "
            + "'^n' counts from the end of an array, a view, a string or a type that conforms to 'Length'",
            [DiagnosticNote.Suggest($"count from its length: '{written}'", new Replacement(fromEnd.Span, written, Applicability.NeedsReview))]));
        return LyrType.Error;
    }

    /// <summary>Whether a value of the type is indexed through <paramref name="iface"/> of std.core:
    /// its own list or a block conforms, or a constraint of a type parameter does. An
    /// array's, a view's and an inline array's index is built in.</summary>
    private bool IndexesThrough(LyrType target, TypeSymbol iface) => target switch
    {
        ArrayOf or SliceOf or InlineArrayOf or ErrorType or PrimitiveType or StringViewType => false,
        TypeParamType tp => tp.Param.Constraints.Any(c => ConstraintInterface(c) is { } ci
            && Conformance.WithParents(ci, _binding).Any(p => ReferenceEquals(p, iface))),
        _ => TypeFacts.SymbolOf(target) is { } symbol && ConformsTo(symbol, iface),
    };

    /// <summary><c>x[k]</c> as the call <c>x.{method}(…)</c>, checked as one written and stored on
    /// <paramref name="at"/> for the lowering — the read on the index expression, the write on
    /// the assignment.</summary>
    private LyrType DesugarIndex(IndexExpr ix, Expr at, string method, Expr[] arguments, SymbolTable scope)
    {
        var member = new MemberExpr(ix.Target, method, IsOptional: false, ix.Span) { MemberSpan = default };
        var call = new CallExpr(member, arguments, at.Span);
        var type = CheckExpr(call, scope);
        if (type.IsError) return LyrType.Error;
        _result.DesugarOperator(at, call);
        return type;
    }

    /// <summary>Why a value of the type is not written through its index, or <c>null</c> where
    /// it is: it conforms to <c>Index</c> and not to <c>IndexSet</c>.</summary>
    private string? NotWrittenByIndex(LyrType holder) =>
        _coreIndexSet is { } writeIndex && IndexesThrough(holder, writeIndex)
            ? null
            : $"'{TypeFacts.Display(holder)}' is read by index and not written — it conforms to 'Index', not to 'IndexSet'";

    /// <summary>
    /// <c>x[k]++</c> and <c>x[k]--</c> on a type's own index: the read is the
    /// <c>x.index(k)</c> the operand already is, the write <c>x.setIndex(k, …)</c> — stored on
    /// the operator's node, the operand standing where the new value goes; the lowering
    /// evaluates <c>x</c> and <c>k</c> once for the two. False where the type is not written
    /// by index, said here.
    /// </summary>
    private bool WriteThroughIndex(Expr operand, Expr at, SymbolTable scope)
    {
        if (operand is not IndexExpr { Index: not SliceRangeExpr } ix || _result.OperatorCallOf(ix) is null) return true;
        if (NotWrittenByIndex(_result.TypeOf(ix.Target) ?? LyrType.Error) is { } readOnly)
        {
            Report(at.Span, "LYR-SEM0019", readOnly);
            return false;
        }

        var outer = _typedTarget;
        _typedTarget = ix;
        try { return !DesugarIndex(ix, at, "setIndex", [KeyOf(ix), ix], scope).IsError; }
        finally { _typedTarget = outer; }
    }

    /// <summary>The key a type's own index was read under: the index as written, or for
    /// <c>x[^n]</c> the <c>x.length() - n</c> it stands for — the write takes the same node.</summary>
    private Expr KeyOf(IndexExpr ix) =>
        _result.OperatorCallOf(ix) is CallExpr { Arguments: [var key, ..] } ? key : ix.Index;

    /// <summary>
    /// The index is an <c>int</c>: a narrower integer widens to it as at any
    /// coercion site, a <c>uint</c> or a <c>uint64</c> is converted with <c>as</c>, nothing else
    /// stands there. <c>^n</c> counts from the end: sugar for <c>length() - n</c> of the
    /// indexed value, so it stands inside <c>[…]</c> only and on a value that has a length.
    /// </summary>
    private void CheckIndexValue(Expr index, LyrType target, SymbolTable scope)
    {
        if (index is UnaryExpr { Operator: UnaryOp.FromEnd } fromEnd)
        {
            var n = CheckExpr(fromEnd.Operand, scope, LyrType.Int);
            if (!n.IsError) CheckAssignable(fromEnd.Operand, n, LyrType.Int, fromEnd.Operand.Span);
            _result.SetType(fromEnd, LyrType.Int);
            if (target is not (ArrayOf or SliceOf or InlineArrayOf or StringViewType or PrimitiveType { Kind: PrimitiveKind.String }
                    or ErrorType))
                _de.Report("LYR-SEM0114", Severity.Error, fromEnd.Span,
                    $"'^' counts from the end of a value that has a length; '{TypeFacts.Display(target)}' has none");
            return;
        }

        var t = CheckExpr(index, scope, LyrType.Int);
        if (t.IsError) return;
        if (TypeFacts.IsInteger(t) && !LyrType.Equal(t, LyrType.Int) && !TypeFacts.Widens(t, LyrType.Int))
            _de.Report("LYR-SEM0007", Severity.Error, index.Span,
                $"an index is an 'int'; a '{TypeFacts.Display(t)}' does not widen to it — convert with 'as int'");
        else if (!TypeFacts.IsInteger(t))
            _de.Report("LYR-SEM0007", Severity.Error, index.Span, $"an index is an 'int', got '{TypeFacts.Display(t)}'");
    }

    /// <summary>
    /// A view of an inline array is taken where the array is HEAP-RESIDENT: a field
    /// of an object, an element of an array or of a view, or inside a struct that is — reached
    /// through a reference somewhere on the way. A view of a local, a parameter or a field of a
    /// struct local would point into a frame that may end before the view does; that array is
    /// copied or passed whole instead.
    /// </summary>
    private LyrType ViewOfInline(Expr array, InlineArrayOf type, Span span)
    {
        if (IsHeapResident(array)) return new SliceOf(type.Element);
        _de.Report("LYR-SEM0115", Severity.Error, span,
            "a view of an inline array is taken only where the array lies in the heap — this one lies in a frame",
            DiagnosticNote.Help("copy it into an object (a field of a class or an element of an array), or pass the array itself"));
        return LyrType.Error;
    }

    private bool IsHeapResident(Expr expr)
    {
        switch (expr)
        {
            case IndexExpr ix:
                return _result.TypeOf(ix.Target) is ArrayOf or SliceOf || IsHeapResident(ix.Target);
            case MemberExpr m:
                return TypeFacts.KindOf(_result.TypeOf(m.Target)) == TypeSymbolKind.Class || IsHeapResident(m.Target);
            case ThisExpr t:
                return TypeFacts.KindOf(_result.TypeOf(t)) == TypeSymbolKind.Class;
            default:
                return false;
        }
    }

    private LyrType CheckArrayLit(ArrayLitExpr arr, SymbolTable scope, LyrType? expected)
    {
        // A literal where a 'FromArrayLiteral<T>' is expected: the elements check
        // against T, and the literal is that type's 'fromLiteral' of them — 'let s: Set<int> = [1, 2]',
        // 'let m: Map<string, int> = [("a", 1)]'. The empty one too: the type gives its element.
        // Through '?' as every coercion: with '?Set<int>' expected the literal is the set,
        // and the place wraps it.
        var literalTarget = expected is Optional { Inner: var inner } ? inner : expected;
        if (literalTarget is not null && _fromArrayLiteral is { } fromLiteral && LiteralElement(literalTarget, fromLiteral) is { } into)
        {
            foreach (var element in arr.Elements)
                CheckAssignable(element, CheckExpr(element, scope, into), into, element.Span);
            _result.RecordLiteralInto(arr, into);
            return literalTarget;
        }

        // '[a, b, c]' where a 'T[3]' is expected builds the inline array: the
        // literal has exactly the length the type says, or it is refused.
        if (expected is InlineArrayOf inline)
        {
            foreach (var element in arr.Elements)
                CheckAssignable(element, CheckExpr(element, scope, inline.Element), inline.Element, element.Span);
            if (arr.Elements.Length != inline.Length)
                return Report(arr.Span, "LYR-SEM0228",
                    $"'{TypeFacts.Display(inline)}' holds {inline.Length} elements; the literal has {arr.Elements.Length}");
            return inline;
        }

        // A view's element type too: 'take([1, 2])' with 'take(s: Slice<uint8>)'
        // checks the elements against 'uint8' as 'let a: uint8[] = [1, 2]' does; the array the
        // literal builds then stands for the view at the site (§5.2 rule 4).
        var elemExpected = expected switch { ArrayOf ea => ea.Element, SliceOf sv => sv.Element, _ => null };
        if (arr.Elements.Length == 0)
        {
            // Empty: the element type comes from the context alone. Without one it is open — a
            // coercion site may still close it (AdaptEmptyArray), a view's among them —, and it is
            // judged when the unit is done (JudgeContextless).
            if (elemExpected is null) _contextless.Add(arr);
            return new ArrayOf(elemExpected ?? LyrType.Error);
        }
        // With a context the elements check AGAINST it (§3.1 since 2.1): an unsuffixed literal
        // adapts, a misfit is the ordinary assignment error per element, and the array has the
        // context's element type. Without one the elements unify among themselves, as always.
        if (elemExpected is not null && !elemExpected.IsError)
        {
            foreach (var element in arr.Elements)
                CheckAssignable(element, CheckExpr(element, scope, elemExpected), elemExpected,
                    element.Span);
            return new ArrayOf(elemExpected);
        }

        var first = CheckExpr(arr.Elements[0], scope, elemExpected);
        for (var i = 1; i < arr.Elements.Length; i++)
        {
            var t = CheckExpr(arr.Elements[i], scope, elemExpected);
            if (!LyrType.Equal(t, first) && !t.IsError && !first.IsError)
                _de.Report("LYR-SEM0009", Severity.Error, arr.Elements[i].Span,
                    $"array elements must share a type: '{TypeFacts.Display(first)}' vs '{TypeFacts.Display(t)}'");
        }
        return new ArrayOf(first);
    }

    /// <summary>
    /// <c>p with { x = 3, pos.y = 4 }</c>: a copy of <c>p</c> with the
    /// named fields replaced, of <c>p</c>'s type — on a struct only: a class would be a
    /// clone with a new identity, a tuple has no field names. A path reaches into a struct the
    /// value holds by value; a field named twice is refused, a field the type does not
    /// have too; no field needs <c>var</c>, since nothing is written in place. The values
    /// see the old <c>p</c>: they are expressions over it, and the copy is what changes.
    /// </summary>
    /// <summary>What an assignment writes and does not read.</summary>
    private readonly HashSet<Expr> _written = new(ReferenceEqualityComparer.Instance);

    /// <summary>Which field a union holds is the program's to know: reading one is read in an
    /// <c>unsafe</c> block, writing one is not.</summary>
    private void RequireUnsafeUnionRead(MemberExpr mem)
    {
        var holder = _result.TypeOf(mem.Target);
        if (_result.IsPointeeField(mem) && PointerTypes.TryRead(holder!, out var pointee, out _)) holder = pointee;
        if (holder is not NamedRef { Symbol: var union } || !IsUnion(union) || _written.Contains(mem)
            || union.Members.LookupLocal(mem.Member) is not FieldSymbol)
            return;
        for (var i = 0; i < _unsafeOperations.Count; i++) _unsafeOperations[i]++;
        if (_unsafeDepth == 0)
            _de.Report("LYR-SEM0233", Severity.Error, mem.Span,
                $"'.{mem.Member}' of 'union {union.Name}' reads bytes another field may have written, which the "
                + "compiler cannot check: read it in an 'unsafe { … }' block");
    }

    private LyrType CheckWith(WithExpr w, SymbolTable scope)
    {
        var target = CheckExpr(w.Target, scope);
        if (target.IsError) { foreach (var f in w.Fields) CheckExpr(f.Value, scope); return LyrType.Error; }
        if (TypeFacts.KindOf(target) != TypeSymbolKind.Struct || TypeFacts.SymbolOf(target) is { } held && (IsUnion(held) || IsBits(held)))
        {
            foreach (var f in w.Fields) CheckExpr(f.Value, scope);
            return Report(w.Span, "LYR-SEM0116",
                $"'with' copies a struct with fields replaced; '{TypeFacts.Display(target)}' is "
                + (TypeFacts.KindOf(target) == TypeSymbolKind.Class ? "a class — an object is changed in place, or cloned"
                    : target is TupleOf ? "a tuple, which has no fields to name" : "no struct"));
        }

        // A copy with fields replaced is a construction: where the initializer may not
        // stand, neither may 'with' — the copy would hand out what the factory keeps.
        if (TypeFacts.SymbolOf(target) is { } copied && HiddenField(copied) is { } hidden)
            _de.Report("LYR-RES0009", Severity.Error, w.Span,
                $"'{copied.Name}' cannot be copied with 'with' here: {_comp.Hidden(hidden)}");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in w.Fields)
        {
            var key = string.Join(".", field.Path);
            if (!seen.Add(key))
                _de.Report("LYR-SEM0070", Severity.Error, field.Span, $"duplicate field '{key}' in 'with'");

            // Walk the path: every segment but the last names a struct held by value.
            var holder = target;
            LyrType? fieldType = null;
            for (var i = 0; i < field.Path.Length; i++)
            {
                if (TypeFacts.KindOf(holder) != TypeSymbolKind.Struct)
                {
                    _de.Report("LYR-SEM0116", Severity.Error, field.Span,
                        $"'{string.Join(".", field.Path.Take(i))}' is a '{TypeFacts.Display(holder)}', not a struct — a path in 'with' reaches through structs only");
                    fieldType = null;
                    break;
                }
                var owner = TypeFacts.SymbolOf(holder)!;
                if (owner.Members.LookupLocal(field.Path[i]) is not FieldSymbol fs)
                {
                    _de.Report("LYR-SEM0015", Severity.Error, field.Span, $"'{owner.Name}' has no field '{field.Path[i]}'");
                    fieldType = null;
                    break;
                }
                if (i == field.Path.Length - 1) _result.BindRef(field, fs);
                var subst = holder is GenericInstance gi ? SubstMap(gi) : EmptySubst;
                fieldType = Substitute(FieldType(fs), subst);
                holder = fieldType;
            }

            if (fieldType is null) { CheckExpr(field.Value, scope); continue; }
            CheckAssignable(field.Value, CheckExpr(field.Value, scope, fieldType), fieldType, field.Span);
        }
        return target;
    }

    private LyrType CheckStructInit(StructInitExpr si, SymbolTable scope, LyrType? expected)
    {
        // '.Rect { w = 1 }': the variant of the enum this position expects.
        if (si.IsImplicit)
        {
            if (EnumFromExpected(expected) is { } target
                && target.def.Members.LookupLocal(si.Path[0]) is EnumVariantSymbol implied)
                return CheckVariantInit(si, implied, target.def, target.instance, scope);
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return Report(si.Span, "LYR-SEM0113", EnumFromExpected(expected) is { } known
                ? $"'{known.def.Name}' has no variant '{si.Path[0]}'"
                : $"'.{si.Path[0]} {{ … }}' names a variant of the type this position expects — "
                  + (expected is null || expected.IsError ? "this position expects no particular type; name the enum"
                      : $"this position expects '{TypeFacts.Display(expected)}', which is not an enum"));
        }

        var (sym, owner, ownerInstance) = ResolveInitPath(si.Path, scope, si.Span);

        // An enum struct variant: qualified (Shape.Triangle { … }) or contextual (Triangle { … } in a
        // position with an expected enum type).
        if (sym is EnumVariantSymbol ev && owner is not null)
            return CheckVariantInit(si, ev, owner, ownerInstance ?? ExpectedInstance(expected, owner), scope);
        if (sym is null && si.Path.Length == 1 && EnumFromExpected(expected) is { } ex
            && ex.def.Members.LookupLocal(si.Path[0]) is EnumVariantSymbol cev)
            return CheckVariantInit(si, cev, ex.def, ex.instance, scope);

        // A name from a module that could not be found — 'Rect { … }' or 'missing.Rect { … }' — was
        // reported at its import (LYR-RES0003); the initializer is the error type, its fields checked.
        if (sym is ExternalSymbol || scope.Lookup(si.Path[0]) is ExternalSymbol)
        {
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return LyrType.Error;
        }

        GenericInstance? aliasedInstance = null;
        if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasSym)
        {
            if (si.TypeArguments.Length > 0 && aliasSym.Generics.Length == 0)
            {
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(si.TypeArguments, si.NameSpan),
                    $"the type alias '{aliasSym.Name}' expects 0 type argument(s), got {si.TypeArguments.Length}")
                {
                    Labels = aliasSym.Declaration is INamedDecl alDecl ? [new LabeledSpan(alDecl.NameSpan, "declared without type parameters here")] : null,
                });
                foreach (var f in si.Fields) CheckExpr(f.Value, scope);
                return LyrType.Error;
            }
            var use = si.TypeArguments.Length > 0 ? new NamedType(si.Path, si.TypeArguments, si.Span) { NameSpan = si.NameSpan } : null;
            var expanded = ExpandAlias(aliasSym, use is not null ? scope : DeclarationScope(aliasSym), use, si.Span);
            if (expanded.IsError)
            {
                foreach (var f in si.Fields) CheckExpr(f.Value, scope);
                return LyrType.Error;
            }
            if (expanded is GenericInstance gi) { sym = gi.Definition; aliasedInstance = gi; }
            else if (expanded is NamedRef nr) sym = nr.Symbol;
            else sym = TypeFacts.SymbolOf(expanded);
        }

        if (sym is not TypeSymbol ts)
        {
            var siNameAt = si.NameSpan.File.IsValid ? si.NameSpan : si.Span;
            if (sym is null)
                Report(siNameAt, "LYR-SEM0011", $"unknown type '{string.Join('.', si.Path)}'",
                    si.Path is [var single]
                        ? NameSuggestion.Note(single, NamesIn(scope, typesOnly: true))
                        : null);
            // Names alone after a name that is no type: 'run { a, b }' meant the parameters of a
            // trailing block, which end with '=>'.
            else if (si.Fields.Any(f => f.IsShorthand))
            {
                var names = string.Join(", ", si.Fields.Select(f => f.Name));
                _de.Report("LYR-SEM0011", Severity.Error, siNameAt,
                    $"'{string.Join('.', si.Path)}' is no type, and '{{ {names} }}' reads as an initializer's fields",
                    DiagnosticNote.Help($"a trailing block names its parameters before '=>': '{si.Path[^1]} {{ {names} => … }}'"));
            }
            // A name that is no type, before braces that read as an initializer's: 'run { x = 5 }'.
            // It said nothing — the error type went on to the lowering, which stopped on it. The
            // likeliest meaning is a trailing block whose assignment lacks its ';'.
            else
                _de.Report("LYR-SEM0011", Severity.Error, siNameAt,
                    $"'{string.Join('.', si.Path)}' is no type, and '{{ {si.Fields.FirstOrDefault()?.Name ?? "…"} = … }}' "
                    + "reads as an initializer's fields",
                    DiagnosticNote.Help("a trailing block that assigns ends the assignment with ';' — "
                        + $"'{si.Path[^1]} {{ {si.Fields.FirstOrDefault()?.Name ?? "x"} = …; }}'"));
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return LyrType.Error;
        }

        // The initializer names its type, and until now that name was resolved and dropped — the
        // enum variant case records its symbol, this one did not, so nothing knew that
        // 'Point { … }' refers to Point. Safe to record only now that no consumer reads this table
        // to decide what KIND of receiver an expression is.
        _result.BindRef(si, ts);

        // A type with a field this module may not name is built where it may: by its factory, in
        // a module that names all of it — what a reader cannot
        // see is an invariant it cannot keep. Rust and Swift draw the same line. One error; the
        // fields check on as usual.
        if (HiddenField(ts) is { } hidden)
            _de.Report(new Diagnostic("LYR-RES0009", Severity.Error, si.NameSpan.File.IsValid ? si.NameSpan : si.Span,
                $"'{ts.Name}' cannot be built here: {_comp.Hidden(hidden)} — its factory builds it")
            {
                Labels = Compilation.HiddenLabel(hidden) is { } hl ? [hl] : null,
            });

        // A generic type takes its type arguments from what is WRITTEN, else from the context,
        // else from the FIELD VALUES, as a call takes them from its arguments:
        // 'P { v = 1 }' with no context anywhere is a 'P<int>'.
        LyrType result;
        Dictionary<GenericParamSymbol, LyrType> subst;
        Dictionary<StructInitField, LyrType>? prechecked = null;
        if (aliasedInstance is not null)
        {
            subst = SubstMap(aliasedInstance);
            result = aliasedInstance;
        }
        else if (ts.Generics.Length > 0 || si.TypeArguments.Length > 0)
        {
            // Written arguments beat the context, as they do for an enum variant: 'Box<int> { … }'
            // says itself which instance is meant, and that holds where there is no context at all.
            LyrType[] args;
            if (si.TypeArguments.Any(IsPlaceholder))
                args = FillPlaceholders(si, ts, expected, scope, out prechecked);
            else if (si.TypeArguments.Length > 0)
            {
                var resolvedArgs = si.TypeArguments.Select(a => ResolveType(a, scope)).ToArray();
                CheckNeverArguments(ts.Generics, resolvedArgs, si.TypeArguments);
                args = FillDefaults(ts, resolvedArgs);
            }
            else if (InstanceFromExpected(expected, ts) is { } fromContext)
                args = fromContext.Arguments;
            else
                args = FillPlaceholders(si, ts, expected, scope, out prechecked);

            // arguments the context gave were refused where the context names them: the
            // annotation's error is the one, and the initializer that takes them says nothing more
            if (args.Length != ts.Generics.Length && si.TypeArguments.Length == 0 && InstanceFromExpected(expected, ts) is not null)
                return LyrType.Error;
            if (args.Length != ts.Generics.Length)
            {
                var siNameAt = si.NameSpan.File.IsValid ? si.NameSpan : si.Span;
                var arityAt = si.TypeArguments.Length > 0 ? TypeArgsSpan(si.TypeArguments, siNameAt) : siNameAt;
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, arityAt,
                    $"generic type '{ts.Name}' expects {ts.Generics.Length} type argument(s), got "
                    + $"{args.Length} — write them ('{ts.Name}<…> {{ … }}') or use it where the type "
                    + "is known")
                {
                    Labels = GenericParamDeclLabel(ts.Generics),
                });
                // Poison instead of checking the fields against UNBOUND parameters: each would
                // add a "cannot assign 'X' to 'T'" behind the one actual cause.
                return LyrType.Error;
            }
            var gi = new GenericInstance(ts, args);
            subst = SubstMap(gi);
            CheckConstraints(ts.Generics, args, si.NameSpan.File.IsValid ? si.NameSpan : si.Span, writtenArgs: si.TypeArguments);
            result = gi;
        }
        else
        {
            result = new NamedRef(ts);
            subst = EmptySubst;
        }

        // One value per field: the lowering writes fields by name, and a second write has no slot to
        // land in. The first occurrence stands; each repeat is reported at its own span, and its
        // value is still checked below so faults inside it surface too.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in si.Fields)
        {
            if (!seen.Add(field.Name))
                _de.Report("LYR-SEM0070", Severity.Error, field.Span,
                    $"duplicate field '{field.Name}' in initializer for '{ts.Name}'");
            if (ts.Members.LookupLocal(field.Name) is FieldSymbol fs)
            {
                // The initializer field names the declared field, and until now that reference was
                // resolved and dropped — 'x = 1' is a use of 'x' the same way the initializer's
                // head is a use of the type, and every-place-this-name-occurs was blind to it.
                _result.BindRef(field, fs);

                var ft = Substitute(FieldType(fs), subst);
                var given = prechecked is not null && prechecked.TryGetValue(field, out var early)
                    ? early : CheckExpr(field.Value, scope, ft);
                CheckAssignable(field.Value, given, ft, field.Span);
                CheckBitsValue(fs, field.Value);
                if (IsBits(ts)) RefuseNullInBits(fs, field.Value, given);
            }
            else
            {
                _de.Report("LYR-SEM0015", Severity.Error, field.Span, $"'{ts.Name}' has no field '{field.Name}'");
                CheckExpr(field.Value, scope);
            }
        }

        // what a 'bits' value's text leaves out is zero bits
        if (IsBits(ts)) { }
        else if (!IsUnion(ts))
            ReportOmittedFields(si.Span, ts.Name, DeclaredFields(ts.Declaration), seen, si.Fields, si.Rounds.Length);
        else if (si.Fields.Length != 1)
            _de.Report("LYR-SEM0106", Severity.Error, si.Span,
                $"initializer for 'union {ts.Name}' writes {si.Fields.Length} fields: a value holds one");
        return result;
    }

    /// <summary>
    /// The type arguments of <c>Pair&lt;_, string&gt; { first = 3, second = "x" }</c>:
    /// what is written stands, a placeholder comes from the context when the position names
    /// an instance, else from the field values — each checked with as much of its field type as
    /// is known, its type binding what is open, the way a call's arguments bind its parameters.
    /// An initializer without a list is one whose every argument is a placeholder:
    /// what the context does not answer, the values do.
    /// </summary>
    /// <param name="prechecked">The values checked on the way, so the caller checks none twice;
    /// <c>null</c> when the context answered.</param>
    private LyrType[] FillPlaceholders(StructInitExpr si, TypeSymbol ts, LyrType? expected,
        SymbolTable scope, out Dictionary<StructInitField, LyrType>? prechecked)
    {
        prechecked = null;
        var written = si.TypeArguments.Length == 0
            ? new LyrType?[ts.Generics.Length]
            : si.TypeArguments.Select(a => IsPlaceholder(a) ? null : ResolveType(a, scope)).ToArray();
        if (written.Length != ts.Generics.Length)
            return written.Select(a => a ?? LyrType.Error).ToArray(); // the count is reported by the caller

        if (InstanceFromExpected(expected, ts) is { } fromContext)
            return written.Select((a, i) => a ?? fromContext.Arguments[i]).ToArray();

        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < written.Length; i++)
            if (written[i] is { } bound) map[ts.Generics[i]] = bound;

        prechecked = new Dictionary<StructInitField, LyrType>(ReferenceEqualityComparer.Instance);
        var reported = _de.Diagnostics.Count;
        foreach (var field in si.Fields)
        {
            if (ts.Members.LookupLocal(field.Name) is not FieldSymbol fs || prechecked.ContainsKey(field)) continue;
            var declared = FieldType(fs);
            InferFromLiteral(declared, field.Value, map, scope);
            var partial = Substitute(declared, map);
            var given = CheckExpr(field.Value, scope, HasOpenParam(partial, map) ? null : partial);
            prechecked[field] = given;
            UnifyInfer(declared, given, map, field.Value.Span);
        }

        // A value that fixes no type on its own ('[]', 'null') binds the parameter to a type with
        // a hole in it; that is not an answer, and it is reported as none — unless the value was
        // already reported, and a second line would be noise behind the cause.
        var filled = new LyrType[written.Length];
        for (var i = 0; i < filled.Length; i++)
        {
            if (written[i] is { } bound) filled[i] = bound;
            else if (map.TryGetValue(ts.Generics[i], out var inferred) && !ContainsError(inferred)
                     && Unfixed(inferred) is null) filled[i] = inferred;
            else
            {
                if (_de.Diagnostics.Count == reported)
                    _de.Report("LYR-SEM0060", Severity.Error, si.TypeArguments.Length > i ? si.TypeArguments[i].Span : si.Span,
                        $"cannot infer type argument '{ts.Generics[i].Name}' for '{ts.Name}' — no field "
                        + (si.TypeArguments.Length > 0 ? "value determines it; write it"
                            : $"value determines it; write it: '{ts.Name}<…> {{ … }}'"));
                filled[i] = LyrType.Error;
            }
        }
        return filled;
    }

    /// <summary>The fields a type declares, in declaration order; empty for anything else.</summary>
    private static IReadOnlyList<FieldDecl> DeclaredFields(Node? declaration) => declaration switch
    {
        ClassDecl c => c.Members.OfType<FieldDecl>().ToArray(),
        StructDecl v => v.Members.OfType<FieldDecl>().ToArray(),
        _ => [],
    };

    /// <summary>
    /// An initializer that leaves a field without a default unset (<c>LYR-SEM0106</c>).
    ///
    /// <para>IT WAS THE LOWERING'S JOB, and the lowering has no business refusing a program: the
    /// same omission answered <c>LYR-ICE0002</c> with the note "this compiler version cannot lower
    /// it yet", which is a promise about a future release for a program that will never be valid.
    /// §12.1 reserves that code for VALID Lyric, so the check belongs here — where it also reaches
    /// <c>lyrc check</c>, which never lowers and therefore used to answer "ok".</para>
    ///
    /// <para>EVERY missing field at once, not the first. The lowering threw on the first one it
    /// met, so a three-field omission took three compiles to find; a checker that can see all of
    /// them has no reason to hand them out one at a time.</para>
    /// </summary>
    private void ReportOmittedFields(Span span, string owner, IReadOnlyList<FieldDecl> declared,
        HashSet<string> given, StructInitField[] written, int rounds)
    {
        // A '?T' field has the default 'null' without saying so.
        var missing = declared.Where(f => f.Default is null && !f.Recovered && f.Type is not NullableType && !given.Contains(f.Name))
            .Select(f => f.Name).ToArray();
        if (missing.Length == 0) return;

        _de.Report("LYR-SEM0106", Severity.Error, span, missing.Length == 1
            ? $"initializer for '{owner}' omits field '{missing[0]}', which has no default"
            : $"initializer for '{owner}' omits {missing.Length} fields with no default: "
              + string.Join(", ", missing.Select(m => $"'{m}'")),
            OmittedFieldsRepair(span, written, rounds, missing));
    }

    /// <summary>
    /// The omitted fields written into the initializer, each set to <c>panic("not written yet")</c>
    /// — a value of every type, which the program stops at where the author has not said one yet,
    /// as the arms of "add missing match arms" do. A reader chooses the real values, so it is
    /// never applied without one. Not offered for an initializer a macro round wrote.
    /// </summary>
    private DiagnosticNote[] OmittedFieldsRepair(Span init, StructInitField[] written, int rounds, string[] missing)
    {
        if (rounds > 0 || !init.File.IsValid || _currentModule is not { } current
            || _comp.Unwatched(current) || _comp.IsNative(current)
            || written.Any(f => !f.Span.File.IsValid || f.Span.File != init.File)) return [];
        var text = _comp.Sources.GetText(init.File);
        var items = string.Join(", ", missing.Select(m => $"{m} = panic(\"not written yet\")"));
        Replacement fix;
        if (written.Length > 0)
        {
            var at = written.Max(f => f.Span.End);
            fix = new Replacement(new Span(init.File, at, at), ", " + items, Applicability.NeedsReview);
        }
        else
        {
            // 'C { }' and 'C {}': the items go before the closing brace
            var close = init.End - 1;
            if (close < 1 || close >= text.Length || text[close] != '}') return [];
            var lead = char.IsWhiteSpace(text[close - 1]) ? "" : " ";
            fix = new Replacement(new Span(init.File, close, close), lead + items + " ", Applicability.NeedsReview);
        }
        return [DiagnosticNote.Suggest($"write the omitted field{(missing.Length == 1 ? "" : "s")} with a placeholder value", fix)];
    }

    // Path resolution for a struct initializer: runs through modules AND type members, meaning enum
    // variants. Yields the final symbol plus, for an enum variant, the surrounding enum type.
    /// <summary>
    /// <c>Pair&lt;int&gt;</c> as the target of a member access.
    ///
    /// <para>The result is a <see cref="NonValueType"/>, as for an ordinary type name: a type is not
    /// a value, and writing it alone gives <c>LYR-SEM0052</c>. It carries the resolved instance
    /// along.</para>
    /// </summary>
    private LyrType CheckTypePath(TypePathExpr tp, SymbolTable scope, LyrType? expected)
    {
        var (sym, _, _) = ResolveInitPath(tp.Path, scope, tp.Span);
        if (sym is FunctionSymbol fs) return CheckInstantiatedFunction(tp, fs, scope, expected);
        if (sym is TypeSymbol { Kind: TypeSymbolKind.Alias } aliasType)
        {
            var use = new NamedType(tp.Path, tp.TypeArguments, tp.Span) { NameSpan = tp.NameSpan };
            var expanded = ExpandAlias(aliasType, scope, use, tp.Span);
            if (expanded.IsError) return LyrType.Error;
            _result.BindRef(tp, aliasType);
            return expanded switch
            {
                GenericInstance gi => new NonValueType(gi.Definition, "type", gi),
                NamedRef nr => new NonValueType(nr.Symbol, "type"),
                _ when TypeFacts.SymbolOf(expanded) is { } target => new NonValueType(target, "type"),
                _ => LyrType.Error,
            };
        }
        if (sym is not TypeSymbol ts)
        {
            foreach (var a in tp.TypeArguments) if (!IsPlaceholder(a)) ResolveType(a, scope);
            if (tp.Path.Length > 1 && (tp.Path[0] == "this" || scope.Lookup(tp.Path[0]) is LocalSymbol or ParameterSymbol or GlobalSymbol))
                return RefuseMemberWithArguments(tp, scope);
            var tpNameAt = tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span;
            return Report(tpNameAt, "LYR-SEM0011", $"unknown type '{string.Join('.', tp.Path)}'",
                tp.Path is [var single]
                    ? NameSuggestion.Note(single, NamesIn(scope, typesOnly: true))
                    : null);
        }

        _result.BindRef(tp, ts);

        var resolvedArgs = tp.TypeArguments.Select(a => ResolveType(a, scope)).ToArray();
        CheckNeverArguments(ts.Generics, resolvedArgs, tp.TypeArguments);
        var args = FillDefaults(ts, resolvedArgs);
        if (args.Length != ts.Generics.Length)
        {
            var tpNameAt = tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span;
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(tp.TypeArguments, tpNameAt),
                $"generic type '{ts.Name}' expects {ts.Generics.Length} type argument(s), "
                + $"got {args.Length}")
            {
                Labels = GenericParamDeclLabel(ts.Generics),
            });
            return new NonValueType(ts, "type");
        }

        CheckConstraints(ts.Generics, args, tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span, writtenArgs: tp.TypeArguments);
        return new NonValueType(ts, "type", new GenericInstance(ts, args));
    }

    /// <summary>
    /// <c>c.gm&lt;int&gt;</c>, read as a path because of the list, whose head is a value: a member
    /// of that value with type arguments, not a type. Nothing but a call binds a method's
    /// parameters, so it is no value, and the member is looked up to say what is there.
    /// </summary>
    private LyrType RefuseMemberWithArguments(TypePathExpr tp, SymbolTable scope)
    {
        // 'this' is a keyword, so no name of that spelling heads a path but the receiver itself.
        Expr target = tp.Path[0] == "this" ? new ThisExpr(tp.Span) : new IdentifierExpr(tp.Path[0], tp.Span);
        foreach (var part in tp.Path[1..^1])
            target = new MemberExpr(target, part, IsOptional: false, tp.Span) { MemberSpan = tp.Span };
        var member = new MemberExpr(target, tp.Path[^1], IsOptional: false, tp.Span) { MemberSpan = tp.Span };
        _calleePosition.Add(member);
        if (CheckExpr(member, scope).IsError) return LyrType.Error;
        return _result.RefOf(member) switch
        {
            FunctionSymbol { Generics.Length: > 0 } generic => Report(tp.Span, "LYR-SEM0052",
                $"generic method '{generic.Name}' is not a value, also with its type arguments written — "
                + "only a call binds them on a receiver; call it, or write a lambda that calls it"),
            FunctionSymbol plain => Report(tp.Span, "LYR-SEM0026",
                $"'{plain.Name}' is not generic and takes no type arguments"),
            _ => Report(tp.Span, "LYR-SEM0026", $"'{tp.Path[^1]}' takes no type arguments"),
        };
    }

    /// <summary>
    /// <c>ident&lt;int&gt;</c> as a value: the INSTANCE of a generic function
    /// is a function value like any monomorphic function, where the bare generic name is none
    /// (<c>LYR-SEM0052</c>, §8.1). The arguments are written; a placeholder among them is filled
    /// from the function type this position expects (<c>let f: fn(int) -&gt; int = ident&lt;_&gt;</c>,
    /// T8), and one nothing determines is reported, as at a call.
    /// </summary>
    private LyrType CheckInstantiatedFunction(TypePathExpr tp, FunctionSymbol fs, SymbolTable scope,
        LyrType? expected)
    {
        // The import shell stays the bound symbol where there is one, as CheckIdentifier binds it,
        // so unused-import accounting sees this reference too.
        var shell = tp.Path is [var single] ? scope.Lookup(single) : null;
        _result.BindRef(tp, shell is ImportBindingSymbol ? shell : fs);

        // A method reached through its type: static, it is a function like any other; with a
        // receiver, nothing here supplies the object — the sentence its monomorphic twin
        // 'Counter.bump' gets, the value form being 'obj.bump'.
        if (!fs.IsStatic && MemberOwnerOf(tp.Path, scope) is not null)
            return Report(tp.Span, "LYR-SEM0055",
                $"'{fs.Name}' is an instance method and needs a receiver — call it on a value, "
                + $"or declare it 'static fn {fs.Name}(…)'");

        if (tp.TypeArguments.Length != fs.Generics.Length)
        {
            foreach (var a in tp.TypeArguments) if (!IsPlaceholder(a)) ResolveType(a, scope);
            var tpNameAt = tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span;
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(tp.TypeArguments, tpNameAt),
                fs.Generics.Length == 0
                    ? $"'{fs.Name}' is not generic and takes no type arguments"
                    : $"generic function '{fs.Name}' expects {fs.Generics.Length} type argument(s), got {tp.TypeArguments.Length}")
            {
                Labels = fs.Generics.Length > 0
                    ? GenericParamDeclLabel(fs.Generics)
                    : fs.Declaration is FunctionDecl fdecl && fdecl.NameSpan.File.IsValid
                        ? [new LabeledSpan(fdecl.NameSpan, "declared without type parameters here")]
                        : null,
            });
            return LyrType.Error;
        }

        var declared = FnTypeOf(fs);
        var map = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < fs.Generics.Length; i++)
            if (!IsPlaceholder(tp.TypeArguments[i]))
            {
                map[fs.Generics[i]] = ResolveType(tp.TypeArguments[i], scope);
                if (map[fs.Generics[i]] is NeverType) CheckNeverArgument(fs.Generics[i], tp.TypeArguments[i].Span);
            }

        // What is written binds first (the rule of the call); the expected function type fills
        // the rest, and only the rest, because UnifyInfer never overwrites.
        if (expected is FnType wanted) UnifyInfer(declared, wanted, map, tp.Span);
        foreach (var generic in fs.Generics)
            if (!map.ContainsKey(generic))
            {
                _de.Report(new Diagnostic("LYR-SEM0060", Severity.Error, tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span,
                    $"cannot infer type argument '{generic.Name}' for '{fs.Name}' — this position "
                    + "expects no particular function type; write it")
                {
                    Labels = SingleGenericParamLabel(generic),
                });
                return LyrType.Error;
            }

        CheckInferredConstraints(fs.Generics, map, tp.NameSpan.File.IsValid ? tp.NameSpan : tp.Span);

        // Which instance is meant is settled here, in declaration order, as for a call.
        _result.SetTypeArguments(tp, fs.Generics.Select(g => map[g]).ToArray());
        return Substitute(declared, map);
    }

    /// <summary>The type whose member the last segment of <paramref name="path"/> is, when the
    /// segment before it names a type; <c>null</c> for a free function, through a module or not.</summary>
    private static TypeSymbol? MemberOwnerOf(string[] path, SymbolTable scope)
    {
        if (path.Length < 2) return null;
        Symbol? cur = scope.Lookup(path[0]);
        if (cur is ImportBindingSymbol ib0) cur = ib0.Target;
        for (var i = 1; i < path.Length - 1 && cur is not null; i++)
        {
            cur = cur switch
            {
                ModuleSymbol mod => mod.Members.LookupLocal(path[i]),
                TypeSymbol t => t.Members.LookupLocal(path[i]),
                _ => null,
            };
            if (cur is ImportBindingSymbol ib) cur = ib.Target;
        }
        return cur as TypeSymbol;
    }

    /// <summary>The <c>_</c> of a type argument list: a position the
    /// inference fills. Only that — anywhere else <see cref="ResolveType"/> refuses it.</summary>
    private static bool IsPlaceholder(TypeNode node) =>
        node is NamedType { Path: ["_"], TypeArguments.Length: 0 };

    private (Symbol? sym, TypeSymbol? owner, GenericInstance? ownerInstance) ResolveInitPath(string[] path, SymbolTable scope, Span span)
    {
        // A public type of std.core is visible without an import, in
        // an initializer as in a type position: 'Exception { text = "…" }'. The scope wins.
        var cur = scope.Lookup(path[0]) ?? ImplicitType(span.File, path[0]);
        if (cur is ImportBindingSymbol ib0)
        {
            // A mention of the import: 'a.Cat { … }' names the module as 'a.make()' does.
            _binding.MarkQualifier(span.File, ib0);
            cur = ib0.Target;
        }
        TypeSymbol? owner = null;
        GenericInstance? ownerInstance = null;
        for (var i = 1; i < path.Length && cur is not null; i++)
        {
            GenericInstance? stepInstance = null;
            if (cur is TypeSymbol { Kind: TypeSymbolKind.Alias, Generics.Length: 0 } stepAlias)
            {
                var expanded = ExpandConcreteAlias(stepAlias, span);
                if (expanded is GenericInstance gi) { cur = gi.Definition; stepInstance = gi; }
                else if (expanded is NamedRef nr) cur = nr.Symbol;
                else if (TypeFacts.SymbolOf(expanded) is { } stepTarget) cur = stepTarget;
            }
            owner = cur as TypeSymbol;
            ownerInstance = stepInstance;
            var throughModule = cur is ModuleSymbol;
            cur = cur switch
            {
                ModuleSymbol mod => mod.Members.LookupLocal(path[i]),
                TypeSymbol t => t.Members.LookupLocal(path[i]),
                _ => null
            };
            if (throughModule) Reach(cur, span);
            if (cur is ImportBindingSymbol ib) cur = ib.Target;
        }
        return cur is EnumVariantSymbol ? (cur, owner, ownerInstance) : (cur, null, null);
    }

    // The expected type (Shape, ?Shape, Opt<int>) yields the enum definition plus its instance.
    private static (TypeSymbol def, GenericInstance? instance)? EnumFromExpected(LyrType? expected)
    {
        var t = expected is Optional o ? o.Inner : expected;
        return t switch
        {
            NamedRef { Symbol: { Kind: TypeSymbolKind.Enum } d } => (d, null),
            GenericInstance { Definition.Kind: TypeSymbolKind.Enum } gi => (gi.Definition, gi),
            _ => null
        };
    }

    private static GenericInstance? ExpectedInstance(LyrType? expected, TypeSymbol owner) =>
        EnumFromExpected(expected) is { } x && ReferenceEquals(x.def, owner) ? x.instance : null;

    /// <summary>
    /// The instance the context asks for, when it is an instance of <paramref name="owner"/>.
    ///
    /// <para>The counterpart of <see cref="ExpectedInstance"/> for a struct or class initializer.
    /// The definition must MATCH: an expectation of <c>Box&lt;int&gt;</c> says nothing about a
    /// <c>Pair { … }</c>, and taking its arguments anyway would silently build the wrong instance.
    /// </para>
    /// </summary>
    private static GenericInstance? InstanceFromExpected(LyrType? expected, TypeSymbol owner)
    {
        var t = expected is Optional o ? o.Inner : expected;
        return t is GenericInstance gi && ReferenceEquals(gi.Definition, owner) ? gi : null;
    }

    private LyrType CheckVariantInit(StructInitExpr si, EnumVariantSymbol ev, TypeSymbol enumTs,
        GenericInstance? instance, SymbolTable scope)
    {
        _result.BindRef(si, ev);
        var v = (EnumVariant)ev.Declaration!;

        // WRITTEN arguments beat the context: 'Ev<int>.Hit { … }' says itself which instance is
        // meant, and that holds where there is no context at all ('let e = …').
        if (si.TypeArguments.Length > 0 && enumTs.Generics.Length > 0)
        {
            var written = si.TypeArguments.Select(a => ResolveType(a, scope)).ToArray();
            if (written.Length != enumTs.Generics.Length)
                _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error, TypeArgsSpan(si.TypeArguments, si.NameSpan),
                    $"generic enum '{enumTs.Name}' expects {enumTs.Generics.Length} type "
                    + $"argument(s), got {written.Length}")
                {
                    Labels = GenericParamDeclLabel(enumTs.Generics),
                });
            else
            {
                CheckConstraints(enumTs.Generics, written, si.NameSpan.File.IsValid ? si.NameSpan : si.Span, writtenArgs: si.TypeArguments);
                instance = new GenericInstance(enumTs, written);
            }
        }

        var subst = instance is not null ? SubstMap(instance) : EmptySubst;

        LyrType result;
        if (instance is not null) result = instance;
        else if (enumTs.Generics.Length > 0 || si.TypeArguments.Length > 0)
        {
            // A generic enum without a context instance, or with type arguments on the variant.
            var siNameAt = si.NameSpan.File.IsValid ? si.NameSpan : si.Span;
            _de.Report(new Diagnostic("LYR-SEM0026", Severity.Error,
                si.TypeArguments.Length > 0 ? TypeArgsSpan(si.TypeArguments, siNameAt) : siNameAt,
                $"generic enum '{enumTs.Name}' expects {enumTs.Generics.Length} type argument(s) "
                + "— write them ('Enum<int>.Variant { … }') or use it where the type is known")
            {
                Labels = GenericParamDeclLabel(enumTs.Generics),
            });
            result = LyrType.Error;
        }
        else result = new NamedRef(enumTs);

        if (v.StructFields is not { } decls)
        {
            _de.Report("LYR-SEM0031", Severity.Error, si.Span, v.TupleFields is not null
                ? $"variant '{ev.Name}' has a tuple payload — construct it as '{ev.Name}(…)'"
                : $"variant '{ev.Name}' has no payload");
            foreach (var f in si.Fields) CheckExpr(f.Value, scope);
            return result;
        }

        // One value per field, as for a struct or class initializer.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in si.Fields)
        {
            if (!seen.Add(field.Name))
                _de.Report("LYR-SEM0070", Severity.Error, field.Span,
                    $"duplicate field '{field.Name}' in initializer for variant '{ev.Name}'");
            if (Array.Find(decls, d => d.Name == field.Name) is { } fd)
            {
                // As for a struct, the field written in an initializer is a use of the declared one.
                if (Array.Find(ev.Fields, s => ReferenceEquals(s.Declaration, fd)) is { } variantField)
                    _result.BindRef(field, variantField);

                var ft = Substitute(ResolveType(fd.Type, enumTs.Members), subst);
                CheckAssignable(field.Value, CheckExpr(field.Value, scope, ft), ft, field.Span);
            }
            else
            {
                _de.Report("LYR-SEM0015", Severity.Error, field.Span, $"variant '{ev.Name}' has no field '{field.Name}'");
                CheckExpr(field.Value, scope);
            }
        }

        ReportOmittedFields(si.Span, ev.Name, decls, seen, si.Fields, si.Rounds.Length);
        return result;
    }

}
