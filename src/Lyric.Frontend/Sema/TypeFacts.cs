using Lyric.Resolver;
using System.Text;

namespace Lyric.Sema;

/// <summary>Classification, display and convertibility of types.</summary>
public static class TypeFacts
{
    /// <summary>
    /// An integer in the sense of the arithmetic rules. <c>char</c> is NOT one:
    /// it is a Unicode scalar value, with no arithmetic and no comparison against a number;
    /// the number behind it is reached through <c>as uint32</c>. Lyric 4 counted it as an
    /// integer so that <c>std.string</c> could ask "is this a digit?" without the host, and paid
    /// for it with a range check on every operation that produced a <c>char</c>.
    ///
    /// <para>The same question is answered a second time in <c>IrVerifier.IsInteger</c>, on
    /// <c>IrType</c> instead of <c>LyrType</c>, because the verifier checks IR without the sema. A
    /// type added here has to be added there too, or the verifier rejects what the sema
    /// allows.</para>
    /// </summary>
    public static bool IsInteger(LyrType t) => t is PrimitiveType p && p.Kind is
        PrimitiveKind.Int or PrimitiveKind.Uint
        or PrimitiveKind.Int8 or PrimitiveKind.Int16 or PrimitiveKind.Int32
        or PrimitiveKind.Uint8 or PrimitiveKind.Uint16 or PrimitiveKind.Uint32;

    public static bool IsChar(LyrType t) => t is PrimitiveType { Kind: PrimitiveKind.Char };

    /// <summary>The width in bits of an integer kind, and whether it is signed. <c>char</c> is
    /// not an integer and has no entry.</summary>
    public static (int Bits, bool Signed)? IntegerShape(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.Int8 => (8, true),
        PrimitiveKind.Int16 => (16, true),
        PrimitiveKind.Int32 => (32, true),
        PrimitiveKind.Int => (64, true),
        PrimitiveKind.Uint8 => (8, false),
        PrimitiveKind.Uint16 => (16, false),
        PrimitiveKind.Uint32 => (32, false),
        PrimitiveKind.Uint => (64, false),
        _ => null,
    };

    /// <summary>
    /// Whether a value of one scalar type stands implicitly where the other is expected
    /// (as in Zig and Java): an integer widens into every integer
    /// type whose RANGE contains its own — <c>int8→int16→int32→int</c>, <c>uint8→…→uint</c>,
    /// and the unsigned into the next wider signed, <c>uint8→int16</c>, <c>uint32→int</c> — and
    /// <c>float32</c> widens into <c>float</c>. Never a narrowing, never an integer into a float
    /// (not even the lossless cases: an integer stays an integer; C#'s <c>long→double</c> loses
    /// bits above 2⁵³ without a word), never <c>char</c> or <c>bool</c>. The rule holds at
    /// coercion sites only — an assignment, an argument, a return — and never inside the
    /// inference: <c>a + b</c> with an <c>int8</c> and an <c>int</c> is still an error.
    /// </summary>
    public static bool Widens(LyrType from, LyrType to)
    {
        if (from is not PrimitiveType source || to is not PrimitiveType target) return false;
        if (source.Kind == target.Kind) return false;
        if (source.Kind == PrimitiveKind.Float32 && target.Kind == PrimitiveKind.Float) return true;
        if (IntegerShape(source.Kind) is not { } s || IntegerShape(target.Kind) is not { } t) return false;
        if (s.Signed && !t.Signed) return false;              // a sign has nowhere to go
        if (s.Signed == t.Signed) return t.Bits > s.Bits;     // same signedness: strictly wider
        return t.Bits > s.Bits;                                // unsigned into signed: needs a bit for the sign
    }

    public static bool IsFloat(LyrType t) => t is PrimitiveType p && p.Kind is
        PrimitiveKind.Float or PrimitiveKind.Float32;

    public static bool IsNumeric(LyrType t) => IsInteger(t) || IsFloat(t);
    public static bool IsBool(LyrType t) => t is PrimitiveType { Kind: PrimitiveKind.Bool };
    public static bool IsString(LyrType t) => t is PrimitiveType { Kind: PrimitiveKind.String };
    public static bool IsVoid(LyrType t) => t is PrimitiveType { Kind: PrimitiveKind.Void };

    private static readonly Dictionary<string, PrimitiveKind> Builtins = new()
    {
        ["int"] = PrimitiveKind.Int, ["uint"] = PrimitiveKind.Uint, ["float"] = PrimitiveKind.Float,
        // The 64-bit names are aliases: 'int64' IS 'int', and displays as 'int'.
        ["int64"] = PrimitiveKind.Int, ["uint64"] = PrimitiveKind.Uint, ["float64"] = PrimitiveKind.Float,
        ["int8"] = PrimitiveKind.Int8, ["int16"] = PrimitiveKind.Int16, ["int32"] = PrimitiveKind.Int32,
        ["uint8"] = PrimitiveKind.Uint8, ["uint16"] = PrimitiveKind.Uint16, ["uint32"] = PrimitiveKind.Uint32,
        ["float32"] = PrimitiveKind.Float32,
        ["bool"] = PrimitiveKind.Bool, ["char"] = PrimitiveKind.Char, ["string"] = PrimitiveKind.String, ["void"] = PrimitiveKind.Void
    };

    public static LyrType? FromBuiltinName(string name) =>
        name == "never" ? LyrType.Never
        : Builtins.TryGetValue(name, out var kind) ? new PrimitiveType(kind) : null;

    /// <summary>Does an integer literal, possibly negated, fit into the target type?</summary>
    public static bool IntLiteralFits(bool negative, ulong magnitude, PrimitiveKind target) => target switch
    {
        PrimitiveKind.Int8 => negative ? magnitude <= 128 : magnitude <= 127,
        PrimitiveKind.Int16 => negative ? magnitude <= 32768 : magnitude <= 32767,
        PrimitiveKind.Int32 => negative ? magnitude <= 2147483648 : magnitude <= 2147483647,
        PrimitiveKind.Int => negative ? magnitude <= 9223372036854775808 : magnitude <= 9223372036854775807,
        PrimitiveKind.Uint8 => !negative && magnitude <= 255,
        PrimitiveKind.Uint16 => !negative && magnitude <= 65535,
        PrimitiveKind.Uint32 => !negative && magnitude <= 4294967295,
        PrimitiveKind.Uint => !negative,

        // No integer literal is a 'char': 'let c: char = 65' names a number where a
        // scalar value belongs; the way is '\u{41}', or '65 as char' through uint32.
        _ => false
    };

    /// <summary>
    /// Does an integer literal fit a FLOAT target exactly? "Fits" is exact by the
    /// specification (§3.1): 2⁵³+1 meeting a <c>float</c> is an error, never a silent
    /// rounding. A magnitude is exactly representable when its significant bit-span — top set
    /// bit down to bottom set bit — fits the target's significand (24 bits for float32, 53 for
    /// float64); the exponent range is no concern, 2⁶⁴ sits far inside both.
    /// </summary>
    public static bool IntLiteralExactInFloat(ulong magnitude, PrimitiveKind target)
    {
        if (magnitude == 0) return true;
        var significand = target is PrimitiveKind.Float32 ? 24 : 53;
        var hi = 63 - System.Numerics.BitOperations.LeadingZeroCount(magnitude);
        var lo = System.Numerics.BitOperations.TrailingZeroCount(magnitude);
        return hi - lo + 1 <= significand;
    }

    /// <summary>
    /// The <see cref="TypeSymbol"/> behind a named type; <c>null</c> when there is none — a scalar,
    /// an array, a function type.
    ///
    /// <para>A named type appears in two forms: <see cref="NamedRef"/> for <c>Box</c> and
    /// <see cref="GenericInstance"/> for <c>Box&lt;int&gt;</c>. Nearly every question asked of it —
    /// which kind, which conformance, which field — has the same answer for both, and handling them
    /// separately means forgetting the second one.</para>
    /// </summary>
    public static TypeSymbol? SymbolOf(LyrType type) => type switch
    {
        NamedRef named => named.Symbol,
        GenericInstance instance => instance.Definition,
        _ => null,
    };

    /// <summary>The kind of a named type: class, struct, enum or interface. <c>null</c> when it is
    /// not a named type.</summary>
    public static TypeSymbolKind? KindOf(LyrType type) => SymbolOf(type)?.Kind;

    /// <summary>std.core's <c>TypeKind</c>, in its declaration order: what a <c>Type</c> says a
    /// type is. The lowering writes the variant by this
    /// index.</summary>
    public static readonly string[] TypeKindNames =
        ["Primitive", "Struct", "Class", "Enum", "Interface", "Optional", "Array", "InlineArray", "Slice", "Tuple", "Function", "Parameter", "Other"];

    /// <summary>std.core's <c>MemberKind</c>, in its declaration order.</summary>
    public static readonly string[] MemberKindNames = ["Function", "Constant", "AssociatedType"];

    /// <summary>The <c>TypeKind</c> of a type, by name.</summary>
    public static string TypeKindNameOf(LyrType type) => type switch
    {
        PrimitiveType => "Primitive",
        Optional => "Optional",
        ArrayOf => "Array",
        InlineArrayOf => "InlineArray",
        SliceOf or StringViewType => "Slice",
        TupleOf => "Tuple",
        FnType => "Function",
        TypeParamType => "Parameter",
        NamedRef or GenericInstance => KindOf(type) switch
        {
            TypeSymbolKind.Struct => "Struct",
            TypeSymbolKind.Class => "Class",
            TypeSymbolKind.Enum => "Enum",
            TypeSymbolKind.Interface => "Interface",
            TypeSymbolKind.Builtin => "Primitive",
            _ => "Other",
        },
        _ => "Other",
    };

    /// <summary>Is this a named type of that kind? The case most callers need, instances
    /// included.</summary>
    public static bool Is(LyrType type, TypeSymbolKind kind) => KindOf(type) == kind;

    /// <summary>Is this a named type of ONE of these kinds?</summary>
    public static bool IsAny(LyrType type, params TypeSymbolKind[] kinds) =>
        KindOf(type) is { } actual && Array.IndexOf(kinds, actual) >= 0;

    /// <summary>
    /// Does <paramref name="actual"/> fit <paramref name="pattern"/>, a type with parameters in it
    /// (a block's <c>List&lt;T&gt;</c>)? The parameters bind in <paramref name="map"/>, a
    /// parameter met twice has to agree; everything else matches by equality.
    /// </summary>
    public static bool Match(LyrType pattern, LyrType actual, Dictionary<GenericParamSymbol, LyrType> map)
    {
        switch (pattern)
        {
            case TypeParamType tp:
                if (map.TryGetValue(tp.Param, out var bound)) return LyrType.Equal(bound, actual);
                map[tp.Param] = actual;
                return true;
            case GenericInstance pg when actual is GenericInstance ag && ReferenceEquals(pg.Definition, ag.Definition)
                && pg.Arguments.Length == ag.Arguments.Length:
                for (var i = 0; i < pg.Arguments.Length; i++)
                    if (!Match(pg.Arguments[i], ag.Arguments[i], map)) return false;
                return true;
            case ArrayOf pa when actual is ArrayOf aa: return Match(pa.Element, aa.Element, map);
            case SliceOf ps when actual is SliceOf sa: return Match(ps.Element, sa.Element, map);
            // 'T[N]' takes an inline array of any length, a written one or another value parameter
            case InlineArrayOf { Param: { } lengthParam } sized when actual is InlineArrayOf other:
                LyrType length = other.Param is { } forwarded ? new TypeParamType(forwarded) : new ValueArg(other.Length);
                if (map.TryGetValue(lengthParam, out var earlier) && !LyrType.Equal(earlier, length)) return false;
                map[lengthParam] = length;
                return Match(sized.Element, other.Element, map);
            case InlineArrayOf pi when actual is InlineArrayOf ai && pi.Length == ai.Length && ReferenceEquals(pi.Param, ai.Param):
                return Match(pi.Element, ai.Element, map);
            case Optional po when actual is Optional ao: return Match(po.Inner, ao.Inner, map);
            case TupleOf pt when actual is TupleOf at && pt.Elements.Length == at.Elements.Length:
                for (var i = 0; i < pt.Elements.Length; i++)
                    if (!Match(pt.Elements[i], at.Elements[i], map)) return false;
                return true;
            // A coroutine: what it yields and returns. What a pull throws binds only
            // where the pattern names it — a block on 'Coroutine<Y, R>' reaches every coroutine of
            // those, as identity asks nothing of the pulls.
            case CoroutineOf pc when actual is CoroutineOf ac:
                return Match(pc.Yield, ac.Yield, map) && Match(pc.Result, ac.Result, map)
                    && (pc.Throws.Length == 0 || pc.Throws.Length == ac.Throws.Length
                        && pc.Throws.Zip(ac.Throws).All(pair => Match(pair.First, pair.Second, map)));
            // A function type (05 §13 rule 6): its parameters, its places, its return and its set.
            case FnType pf when actual is FnType af && pf.Parameters.Length == af.Parameters.Length
                                && pf.Throws.Length == af.Throws.Length && FnType.SamePlaces(pf, af):
                for (var i = 0; i < pf.Parameters.Length; i++)
                    if (!Match(pf.Parameters[i], af.Parameters[i], map)) return false;
                for (var i = 0; i < pf.Throws.Length; i++)
                    if (!Match(pf.Throws[i], af.Throws[i], map)) return false;
                return Match(pf.Return, af.Return, map);
            default:
                return LyrType.Equal(pattern, actual);
        }
    }

    /// <summary>
    /// Whether one assignment of the type parameters makes every pair equal: unification, a
    /// parameter binding the same type wherever it stands and none bound to a type that holds it —
    /// <c>T</c> never is <c>W&lt;T&gt;</c>. A form it does not take apart — a set of types, an
    /// associated type, a form added later — may meet anything where a parameter could be in it: two
    /// conformances are refused rather than let through unseen.
    /// </summary>
    public static bool CanMeet(params (LyrType A, LyrType B)[] pairs)
    {
        var bound = new Dictionary<GenericParamSymbol, LyrType>(ReferenceEqualityComparer.Instance);
        return pairs.All(p => Unify(p.A, p.B, bound));
    }

    // the length of 'T[N]' is a value parameter, which may take any number, or the number itself
    private static LyrType LengthOf(InlineArrayOf array) =>
        array.Param is { } parameter ? new TypeParamType(parameter) : new ValueArg(array.Length);

    private static bool Unify(LyrType a, LyrType b, Dictionary<GenericParamSymbol, LyrType> bound)
    {
        while (a is TypeParamType ta && bound.TryGetValue(ta.Param, out var at)) a = at;
        while (b is TypeParamType tb && bound.TryGetValue(tb.Param, out var bt)) b = bt;
        if (a is TypeParamType x)
        {
            if (b is TypeParamType y && ReferenceEquals(x.Param, y.Param)) return true;
            if (Holds(b, x.Param, bound)) return false;
            bound[x.Param] = b;
            return true;
        }
        if (b is TypeParamType) return Unify(b, a, bound);
        bool All(IEnumerable<LyrType> first, IEnumerable<LyrType> second) =>
            first.Zip(second).All(p => Unify(p.First, p.Second, bound));
        return (a, b) switch
        {
            (GenericInstance g, GenericInstance h) => ReferenceEquals(g.Definition, h.Definition)
                && g.Arguments.Length == h.Arguments.Length && All(g.Arguments, h.Arguments),
            (ArrayOf g, ArrayOf h) => Unify(g.Element, h.Element, bound),
            (SliceOf g, SliceOf h) => Unify(g.Element, h.Element, bound),
            (InlineArrayOf g, InlineArrayOf h) => Unify(LengthOf(g), LengthOf(h), bound) && Unify(g.Element, h.Element, bound),
            (Optional g, Optional h) => Unify(g.Inner, h.Inner, bound),
            (TupleOf g, TupleOf h) => g.Elements.Length == h.Elements.Length && All(g.Elements, h.Elements),
            (FnType g, FnType h) => g.Parameters.Length == h.Parameters.Length && g.Throws.Length == h.Throws.Length
                && All(g.Parameters, h.Parameters) && Unify(g.Return, h.Return, bound),
            (CoroutineOf g, CoroutineOf h) => Unify(g.Yield, h.Yield, bound) && Unify(g.Result, h.Result, bound),
            _ => LyrType.Equal(a, b) || MayHideAParameter(a) || MayHideAParameter(b),
        };
    }

    // Of a pair Unify has no arm for. The forms it takes apart and the leaves are answered by the
    // arms or by equality; two of them that differ in form never meet.
    private static bool MayHideAParameter(LyrType type) => type switch
    {
        PrimitiveType or NamedRef or StringViewType or NeverType or NullType => false,
        GenericInstance or ArrayOf or SliceOf or InlineArrayOf or Optional or TupleOf or FnType or CoroutineOf => false,
        ThrownSet set => set.Members.Any(member => member is not (PrimitiveType or NamedRef or StringViewType)),
        _ => true,
    };

    private static bool Holds(LyrType type, GenericParamSymbol param, Dictionary<GenericParamSymbol, LyrType> bound)
    {
        if (type is TypeParamType p)
            return ReferenceEquals(p.Param, param) || bound.TryGetValue(p.Param, out var through) && Holds(through, param, bound);
        bool Any(IEnumerable<LyrType> parts) => parts.Any(t => Holds(t, param, bound));
        return type switch
        {
            GenericInstance g => Any(g.Arguments),
            ArrayOf a => Holds(a.Element, param, bound),
            SliceOf s => Holds(s.Element, param, bound),
            InlineArrayOf i => Holds(i.Element, param, bound),
            Optional o => Holds(o.Inner, param, bound),
            TupleOf t => Any(t.Elements),
            FnType f => Any(f.Parameters) || Holds(f.Return, param, bound),
            CoroutineOf c => Holds(c.Yield, param, bound) || Holds(c.Result, param, bound),
            _ => false,
        };
    }

    /// <summary>Would this type, written bare before a suffix — '[]', '[3]' — take the suffix
    /// for itself? An optional, a function type, and whatever ends in a set.</summary>
    private static bool TakesTheSuffix(LyrType type) =>
        type is Optional or FnType || PointerTypes.TryRead(type, out _, out _) || EndsInASet(type);

    /// <summary>Does the type's text end in a thrown set — its own, or, a '?' in front, that of
    /// what it is the optional of?</summary>
    private static bool EndsInASet(LyrType type) => type switch
    {
        Optional optional => EndsInASet(optional.Inner),
        GenericInstance { Arguments: [var pointee] } pointer when PointerTypes.IsPointer(pointer.Definition) => EndsInASet(pointee),
        FnType { Throws.Length: > 0 } or GenericInstance { Throws: not null } or CoroutineOf { Throws.Length: > 0 } => true,
        _ => false,
    };

    /// <summary>Could a 'throws' written behind this type be the type's own: a
    /// function type, a coroutine, std.task's task — under any '?'.</summary>
    private static bool CouldTakeASet(LyrType type) => type switch
    {
        Optional optional => CouldTakeASet(optional.Inner),
        GenericInstance { Arguments: [var pointee] } pointer when PointerTypes.IsPointer(pointer.Definition) => CouldTakeASet(pointee),
        FnType or CoroutineOf => true,
        GenericInstance { Definition: { Name: "Task", Home.FullName: "std.task" } } => true,
        _ => false,
    };

    /// <summary>A coroutine's result type in its display: ', R' where it is not void.</summary>
    private static string ResultText(CoroutineOf co, Func<TypeSymbol, string> name, bool labels = true) =>
        IsVoid(co.Result) ? "" : ", " + Render(co.Result, name, labels);

    /// <summary>A function type's set as written after its return type, in one order whatever the
    /// declaration's: the display names an instance, and two orders are one type.</summary>
    private static string ThrownText(LyrType[] thrown, Func<TypeSymbol, string> name, bool labels = true) => thrown.Length switch
    {
        0 => "",
        1 => " throws " + Render(thrown[0], name, labels),
        _ => " throws [" + string.Join(", ", thrown.Select(t => Render(t, name, labels)).Order(StringComparer.Ordinal)) + "]",
    };

    /// <summary>A type as the diagnostics write it: a named type by its name.</summary>
    public static string Display(LyrType t) => Render(t, PlainName);

    /// <summary>A type with <paramref name="name"/> writing each named type in it — the lowering's
    /// key for an instance, where two modules declaring one name must not make one instance of two
    /// types.</summary>
    public static string Display(LyrType t, Func<TypeSymbol, string> name) => Render(t, name);

    /// <summary>A type as <paramref name="name"/> writes its named types, without the labels of
    /// its tuples: a label is no part of the type (03), so two that differ in one have one text.</summary>
    public static string Identity(LyrType t, Func<TypeSymbol, string> name) => Render(t, name, labels: false);

    private static readonly Func<TypeSymbol, string> PlainName = symbol => symbol.Name;

    private static string Render(LyrType t, Func<TypeSymbol, string> name, bool labels = true)
    {
        switch (t)
        {
            case PrimitiveType p: return p.Kind switch
            {
                PrimitiveKind.Int => "int", PrimitiveKind.Uint => "uint", PrimitiveKind.Float => "float",
                PrimitiveKind.Int8 => "int8", PrimitiveKind.Int16 => "int16", PrimitiveKind.Int32 => "int32",
                PrimitiveKind.Uint8 => "uint8", PrimitiveKind.Uint16 => "uint16", PrimitiveKind.Uint32 => "uint32",
                PrimitiveKind.Float32 => "float32",
                PrimitiveKind.Bool => "bool", PrimitiveKind.Char => "char", PrimitiveKind.String => "string", PrimitiveKind.Void => "void",
                _ => "?"
            };
            case NamedRef n: return name(n.Symbol);
            case TypeParamType tp: return tp.Param.Name;
            case GenericInstance { Arguments: [var pointee] } pointer when PointerTypes.IsPointer(pointer.Definition):
                return (pointer.Definition.Name == "Ptr" ? "*mut " : "*") + Render(pointee, name, labels);
            case GenericInstance gi:
                var fixations = gi.Fixations is { Length: > 0 } fs ? fs.Select(f => $"{f.Member.Name} = {Render(f.Type, name, labels)}") : [];
                return name(gi.Definition) + "<" + string.Join(", ", gi.Arguments.Select(a => Render(a, name, labels)).Concat(fixations)) + ">"
                       + (gi.Throws is { } thrown
                           ? " throws" + (thrown is NamedRef { Symbol.Name: "Error" } ? "" : " " + Render(thrown, name, labels))
                           : "");
            case AssocOf a: return Render(a.Base, name, labels) + "." + a.Member.Name;
            case Optional o: return "?" + Render(o.Inner, name, labels);
            // An element type that would take the suffix for itself MUST be parenthesized, as the
            // source writes it: 'fn(int) -> void[]' reads as a function returning 'void[]',
            // '?int[]' as the optional of an array, 'Task<int> throws E[]' as a task that throws
            // an array. Without the parentheses two types that ARE different looked the same —
            // "cannot assign '?int[]' to '?int[]'" — and were the same to the lowering, whose key
            // for an instance this text is: 'Box<(?int)[]>' and 'Box<?int[]>' were one instance.
            case ArrayOf a:
                return (TakesTheSuffix(a.Element) ? $"({Render(a.Element, name, labels)})" : Render(a.Element, name, labels)) + "[]";
            case SliceOf s: return "Slice<" + Render(s.Element, name, labels) + ">";
            case StringViewType: return "StringView";
            case InlineArrayOf ia:
                return (TakesTheSuffix(ia.Element) ? $"({Render(ia.Element, name, labels)})" : Render(ia.Element, name, labels))
                       + $"[{ia.Param?.Name ?? ia.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}]";
            case ValueArg value: return value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case TupleOf tu:
                return "(" + string.Join(", ", tu.Elements.Select((e, i) => labels && tu.Labels?[i] is { } l ? l + ": " + Render(e, name, labels) : Render(e, name, labels))) + ")";
            case FnType f:
                // The return type in the parentheses that say whose a set is,
                // as the source writes them: around one that ends in a set of its
                // own, 'fn() -> (Task<int> throws E)', and around one that could have taken the
                // set behind it, 'fn() -> (Task<int>) throws E'. Without them the two were one text.
                return (f.IsC ? "extern \"C\" " : "")
                       + "fn(" + string.Join(", ", f.Parameters.Select((p, i) => (f.PlaceAt(i) ? "&" : "") + Render(p, name, labels))) + ") -> "
                       + (EndsInASet(f.Return) || (f.Throws.Length > 0 && CouldTakeASet(f.Return))
                           ? $"({Render(f.Return, name, labels)})" : Render(f.Return, name, labels))
                       + ThrownText(f.Throws, name, labels);
            case RangeOf r: return "range<" + Render(r.Element, name, labels) + ">";
            case CoroutineOf co:
                return "Coroutine<" + Render(co.Yield, name, labels) + ResultText(co, name, labels) + ">"
                       + (co.Throws is [NamedRef { Symbol.Name: "Error" }] ? " throws" : ThrownText(co.Throws, name, labels));
            // A set in any order is one set, so its text is in one order.
            case ThrownSet set: return "[" + string.Join(", ", set.Members.Select(m => Render(m, name, labels)).Order(StringComparer.Ordinal)) + "]";
            case NullType: return "null";
            case NeverType: return "never";
            case ErrorType: return "<error>";
            default: return "<?>";
        }
    }
}
