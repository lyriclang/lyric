using Lyric.Resolver;

namespace Lyric.Sema;

public sealed partial class TypeChecker
{
    /// <summary>Can a value of this type be a borrowed view or carry one — a view, a closure, or a
    /// struct, enum, tuple or optional holding one? A class, an array and a string are never
    /// borrowed, and what stands in an array or an inline array is managed. A type parameter and an
    /// associated type may be a view: a generic body is checked once, for every instance.</summary>
    internal bool MayHoldView(LyrType type) => MayHoldView(type, []);

    private bool MayHoldView(LyrType type, HashSet<TypeSymbol> seen) => type switch
    {
        SliceOf or FnType or TypeParamType or AssocOf => true,
        Optional optional => MayHoldView(optional.Inner, seen),
        TupleOf tuple => tuple.Elements.Any(e => MayHoldView(e, seen)),
        _ when TypeFacts.SymbolOf(type) is { Kind: TypeSymbolKind.Struct or TypeSymbolKind.Enum } symbol && seen.Add(symbol) =>
            PayloadTypes(symbol, type).Any(t => MayHoldView(t, seen)),
        _ => false,
    };
}
