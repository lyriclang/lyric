using Lyric.Resolver;
using Lyric.AST;
using Lyric.Core;

namespace Lyric.Sema;

// Semantic types, separate from the syntactic AST TypeNodes. The names differ deliberately
// (NamedRef, Optional, ArrayOf, …), because the TypeChecker uses both namespaces. Equality is
// structural through LyrType.Equal, NOT through record ==, under which arrays would compare by
// reference.

/// <summary>
/// The scalar kinds. <c>int</c>, <c>uint</c> and <c>float</c> are 64 bits wide, and the names
/// <c>int64</c>, <c>uint64</c> and <c>float64</c> are ALIASES of them:
/// one type with two names, the C# form, so a generic instantiates once for both, the FFI maps
/// them once and no <c>as</c> is needed between types of the same width. Lyric 4 kept them
/// distinct, buying a 32-bit portability the language does not need.
/// </summary>
public enum PrimitiveKind
{
    Int, Uint, Float,
    Int8, Int16, Int32,
    Uint8, Uint16, Uint32,
    Float32,
    Bool, Char, String, Void
}

public abstract record LyrType
{
    public static readonly LyrType Error = new ErrorType();
    public static readonly LyrType Null = new NullType();
    public static readonly LyrType Never = new NeverType();
    public static readonly LyrType Bool = new PrimitiveType(PrimitiveKind.Bool);
    public static readonly LyrType Int = new PrimitiveType(PrimitiveKind.Int);
    public static readonly LyrType Float = new PrimitiveType(PrimitiveKind.Float);
    public static readonly LyrType Char = new PrimitiveType(PrimitiveKind.Char);
    public static readonly LyrType String = new PrimitiveType(PrimitiveKind.String);
    public static readonly LyrType Void = new PrimitiveType(PrimitiveKind.Void);
    public static readonly LyrType StringView = new StringViewType();

    /// <summary>Structural type equality.</summary>
    public static bool Equal(LyrType a, LyrType b) => (a, b) switch
    {
        (PrimitiveType x, PrimitiveType y) => x.Kind == y.Kind,
        (NamedRef x, NamedRef y) => ReferenceEquals(x.Symbol, y.Symbol),
        (TypeParamType x, TypeParamType y) => ReferenceEquals(x.Param, y.Param),
        (GenericInstance x, GenericInstance y) => ReferenceEquals(x.Definition, y.Definition) && SameSequence(x.Arguments, y.Arguments)
                                                  && SameFixations(x.Fixations, y.Fixations)
                                                  && (x.Throws is null) == (y.Throws is null)
                                                  && (x.Throws is null || Equal(x.Throws, y.Throws!)),
        // An instance unsaid, inside an interface's own declaration, agrees with any.
        (AssocOf x, AssocOf y) => Equal(x.Base, y.Base) && ReferenceEquals(x.Member, y.Member)
                                  && (x.Instance is null || y.Instance is null || Equal(x.Instance, y.Instance)),
        (Optional x, Optional y) => Equal(x.Inner, y.Inner),
        (ArrayOf x, ArrayOf y) => Equal(x.Element, y.Element),
        (SliceOf x, SliceOf y) => Equal(x.Element, y.Element),
        (StringViewType, StringViewType) => true,
        (InlineArrayOf x, InlineArrayOf y) => x.Length == y.Length && ReferenceEquals(x.Param, y.Param) && Equal(x.Element, y.Element),
        (ValueArg x, ValueArg y) => x.Value == y.Value,
        (TupleOf x, TupleOf y) => SameSequence(x.Elements, y.Elements),
        // The thrown set counts: 'fn() -> int' and 'fn() -> int throws E' are two types —
        // a set, in any order.
        (FnType x, FnType y) => Equal(x.Return, y.Return) && SameSequence(x.Parameters, y.Parameters)
                                && SameSet(x.Throws, y.Throws) && FnType.SamePlaces(x, y) && x.IsC == y.IsC,
        (RangeOf x, RangeOf y) => Equal(x.Element, y.Element),
        // Throwability counts: 'Coroutine<int>' and 'Coroutine<int> throws E' are two types, or
        // the second would pass for the first and the demand would be lost again at the binding.
        (CoroutineOf x, CoroutineOf y) => Equal(x.Yield, y.Yield) && Equal(x.Result, y.Result)
                                          && SameSet(x.Throws, y.Throws),
        (ThrownSet x, ThrownSet y) => SameSet(x.Members, y.Members),
        (ErrorType, ErrorType) => true,
        (NullType, NullType) => true,
        (NeverType, NeverType) => true,
        _ => false
    };

    private static bool SameFixations((AssociatedTypeSymbol Member, LyrType Type)[]? a, (AssociatedTypeSymbol Member, LyrType Type)[]? b)
    {
        if (a is null || a.Length == 0) return b is null || b.Length == 0;
        if (b is null || a.Length != b.Length) return false;
        foreach (var (member, type) in a)
        {
            var other = Array.FindIndex(b, f => ReferenceEquals(f.Member, member));
            if (other < 0 || !Equal(type, b[other].Type)) return false;
        }
        return true;
    }

    /// <summary>Two thrown sets name the same types, in any order. A set names each type
    /// once, so the lengths and one containment decide.</summary>
    private static bool SameSet(LyrType[] a, LyrType[] b) =>
        a.Length == b.Length && a.All(x => b.Any(y => Equal(x, y)));

    private static bool SameSequence(LyrType[] a, LyrType[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!Equal(a[i], b[i])) return false;
        return true;
    }

    public bool IsError => this is ErrorType;
}

public sealed record PrimitiveType(PrimitiveKind Kind) : LyrType;
public sealed record NamedRef(TypeSymbol Symbol) : LyrType;          // a struct, class, enum or interface instance, non-generic

public sealed record TypeParamType(GenericParamSymbol Param) : LyrType; // T inside a generic definition
public sealed record GenericInstance(TypeSymbol Definition, LyrType[] Arguments) : LyrType // Stack<int>
{
    /// <summary><c>Iterator&lt;Item = int&gt;</c>: the associated types this instance of an
    /// interface fixes, <c>null</c> when none. Part of the type's identity.</summary>
    public (AssociatedTypeSymbol Member, LyrType Type)[]? Fixations { get; init; }

    /// <summary>A task's error: <c>Task&lt;T&gt; throws E</c> — what its body
    /// may end with, a thing of the type as on a coroutine; <c>null</c> where it throws
    /// nothing. std.task's <c>Task</c> alone carries one. Part of the type's identity.</summary>
    public LyrType? Throws { get; init; }
}

/// <summary>
/// A set of thrown types, <c>[A, B]</c>, where a type stands for one: what a type parameter binds
/// from a set of several (<c>throws E</c> at a call), what a task carries, what a join of two
/// differing types is. Never of fewer than two members, each once, none itself a set — made through
/// <see cref="Of"/>, which gives <c>never</c> for none and the type itself for one.
///
/// <para>Thrown only, for now: where it lands in a value's place — a variable, a payload — it
/// stands as <see cref="Root"/>, the <c>Error</c> its members share. The members are not part of
/// the order: <c>[A, B]</c> and <c>[B, A]</c> are one set.</para>
/// </summary>
public sealed record ThrownSet : LyrType
{
    private ThrownSet(LyrType[] members, LyrType root) => (Members, Root) = (members, root);

    public LyrType[] Members { get; }

    /// <summary>What a value of the set is until sets are values: the root <c>Error</c>.</summary>
    public LyrType Root { get; }

    /// <summary>The set of <paramref name="types"/>: sets among them flattened, <c>never</c>
    /// dropped, a type named twice once; <c>never</c> for none, the type for one.</summary>
    public static LyrType Of(IEnumerable<LyrType> types, LyrType root)
    {
        var members = new List<LyrType>();
        foreach (var t in types)
            foreach (var member in t is ThrownSet inner ? inner.Members : [t])
                if (member is not NeverType && !members.Any(m => Equal(m, member))) members.Add(member);
        return members.Count switch
        {
            0 => Never,
            1 => members[0],
            _ => new ThrownSet(members.ToArray(), root),
        };
    }

    /// <summary>The type as a value's: a set's root, anything else itself.</summary>
    public static LyrType AsValue(LyrType t) => t is ThrownSet set ? set.Root : t;
}

/// <summary><c>T.Item</c>: the associated type <see cref="Member"/> of whatever
/// <see cref="Base"/> turns out to be — a type parameter until its binding is known, then the
/// conformer's answer. <see cref="Base"/> is a type parameter or <c>Self</c>; a concrete base
/// resolves to its binding and never stays here.</summary>
public sealed record AssocOf(LyrType Base, AssociatedTypeSymbol Member) : LyrType
{
    /// <summary>The instance of a generic interface the question is asked of — <c>Mul&lt;float&gt;</c>'s
    /// <c>Out</c> and <c>Mul&lt;Vec&gt;</c>'s are two (05 §8 rule 3); <c>null</c> where the interface has
    /// no parameters or none is said.</summary>
    public LyrType? Instance { get; init; }
}
public sealed record Optional(LyrType Inner) : LyrType;              // ?T
public sealed record ArrayOf(LyrType Element) : LyrType;             // T[]
/// <summary><c>Slice&lt;T&gt;</c>: a view of <c>T[]</c>. <paramref name="ReadOnly"/> is the view
/// written without <c>mut</c> where that means it (edition 5.4 and std): only code of those reads
/// the flag, and <see cref="LyrType.Equal"/> does not, so it changes no type's identity.</summary>
public sealed record SliceOf(LyrType Element, bool ReadOnly = false) : LyrType
{
    /// <summary>The annotation a view that only reads was written as: where 'mut' would go.
    /// No part of the type.</summary>
    public NamedType? Written { get; init; }

    public bool Equals(SliceOf? other) => other is not null && Element == other.Element && ReadOnly == other.ReadOnly;

    public override int GetHashCode() => HashCode.Combine(Element, ReadOnly);

    /// <summary>The change that makes the view one that writes, where it was written in an
    /// annotation: 'mut ' before the element type.</summary>
    public DiagnosticNote? WriteNote() =>
        ReadOnly && Written is { TypeArguments: [{ Span.File.IsValid: true } element] }
            ? DiagnosticNote.Suggest("a view that is written through is a 'Slice<mut T>'",
                new Replacement(new Span(element.Span.File, element.Span.Start, element.Span.Start), "mut ", Applicability.NeedsReview))
            : null;
}
/// <summary><c>StringView</c>: a view of a string's bytes — read, never written; a
/// <c>Slice&lt;uint8&gt;</c> below the checker.</summary>
public sealed record StringViewType : LyrType;
public sealed record InlineArrayOf(LyrType Element, int Length, GenericParamSymbol? Param = null) : LyrType; // T[N]: N elements inline, a value
/// <summary>The argument of a value parameter: the <c>8</c> of <c>Vec&lt;float32, 8&gt;</c>. It
/// stands in the argument lists of instances and nowhere else.</summary>
public sealed record ValueArg(long Value) : LyrType;
/// <summary>A tuple; the labels, if any, name elements for <c>.x</c> and are no part of the
/// type's identity: <c>(x: int, y: int)</c> and <c>(int, int)</c> are one type.</summary>
public sealed record TupleOf(LyrType[] Elements) : LyrType
{
    public string?[]? Labels { get; init; }
}
public sealed record FnType(LyrType[] Parameters, LyrType Return) : LyrType
{
    /// <summary>What a call of this function may throw: the declared set,
    /// substituted with the function's instance; empty when it throws nothing. Part of the
    /// type's identity as a set; a value with a smaller set coerces to a type with a
    /// larger one, never the reverse.</summary>
    public LyrType[] Throws { get; init; } = [];

    /// <summary>The annotation the type was written as, for a change offered there. No part of
    /// the type.</summary>
    public FunctionType? Written { get; init; }

    /// <summary>A lambda's type only: the function type expected where it stands, whose parameters
    /// say what it keeps. No part of the type.</summary>
    public FnType? Expected { get; init; }

    /// <summary>Which parameters take a place, by position; empty when
    /// none does. Part of the type's identity: <c>fn(&amp;int) -&gt; void</c> is not
    /// <c>fn(int) -&gt; void</c>.</summary>
    public bool[] Places { get; init; } = [];

    /// <summary>Which parameters the function may keep a view of (<c>fn(keep T)</c>), by
    /// position; empty when none. No part of the type's identity: a function that keeps less
    /// stands where one that may keep is wanted, and the other way round is refused where
    /// borrows are checked.</summary>
    public bool[] Kept { get; init; } = [];

    /// <summary><c>extern "C" fn(int) -&gt; int</c>: a pointer to a C function, part of the type's
    /// identity — a Lyric function value is no C function, and a C function is called as C's.</summary>
    public bool IsC { get; init; }

    /// <summary>Whether parameter <paramref name="i"/> takes a place.</summary>
    public bool PlaceAt(int i) => i < Places.Length && Places[i];

    /// <summary>Whether two function types mark the same parameters.</summary>
    public static bool SamePlaces(FnType a, FnType b)
    {
        for (var i = 0; i < Math.Max(a.Parameters.Length, b.Parameters.Length); i++)
            if (a.PlaceAt(i) != b.PlaceAt(i)) return false;
        return true;
    }
}
public sealed record RangeOf(LyrType Element) : LyrType;             // the internal type of 0..9, not a spec type
public sealed record CoroutineOf(LyrType Yield) : LyrType
{
    /// <summary>What the body returns when it ends: <c>Coroutine&lt;Y, R&gt;</c>, read by
    /// <c>result()</c>; <c>void</c> for <c>Coroutine&lt;Y&gt;</c>.</summary>
    public LyrType Result { get; init; } = LyrType.Void;

    /// <summary>
    /// What a PULL of this coroutine may throw, a set as a function's is: empty when it cannot,
    /// the <c>Error</c> of <c>std.core</c> for a typeless <c>throws</c>, otherwise the declared
    /// types, each once.
    ///
    /// <para>Part of the TYPE, and it has to be: the call of a coroutine function runs no body and
    /// cannot throw, so a check at the call is a check at the wrong event. Riding on the local
    /// instead meant the demand vanished at the first field or optional, and a coroutine held in a
    /// field is the idiom this exists for.</para>
    /// </summary>
    public LyrType[] Throws { get; init; } = [];
}
/// <summary>
/// The recovery sentinel. It means "a diagnostic has already been reported here" — not "unknown",
/// not "not computed yet", not "do not care".
///
/// <para>The invariant behind it: whoever sees an <c>ErrorType</c> stays silent, so one error does
/// not turn into an avalanche of follow-ups. Whoever PRODUCES one must therefore have reported
/// first.</para>
///
/// <para><c>Lyric.Tests.Sema.ErrorTypeInvariantTests</c> checks it mechanically: if an
/// <c>ErrorType</c> appears anywhere in a program, a diagnostic has to be present.</para>
/// </summary>
public sealed record ErrorType : LyrType;

/// <summary>
/// The expression NAMES something — a type, a module — that is not a value.
///
/// <para>Distinct from <see cref="ErrorType"/>: <c>Error</c> means "a diagnostic has already been
/// reported here", and every consumer stays silent on it. Mixing the two turns "I do not know what
/// this is" into a silent pass, under which <c>P(1,2,3).nonsense</c> would check out completely
/// without anything being reported.</para>
///
/// <para>Legal at exactly one place: as the TARGET OF A MEMBER ACCESS (<c>Point.new(…)</c>,
/// <c>console.println(…)</c>). Everywhere else <c>TypeChecker.CheckExpr</c> reports
/// <c>LYR-SEM0052</c> and degrades to <see cref="ErrorType"/>, from where the ordinary poison rule
/// applies again.</para>
/// </summary>
/// <param name="Instance">The resolved instance in <c>Pair&lt;int&gt;.of(3)</c>. Without it the
/// member yields its type with <c>T</c> still in it, and the error arrives as "cannot assign 'int'
/// to 'T'" one level too late. <c>null</c> for every non-generic type and every module.</param>
public sealed record NonValueType(Symbol Symbol, string Kind, GenericInstance? Instance = null) : LyrType;
public sealed record NullType : LyrType;                            // the type of the null literal, assignable only to ?T
public sealed record NeverType : LyrType;                           // the return type of panic; a bottom type, not nameable
