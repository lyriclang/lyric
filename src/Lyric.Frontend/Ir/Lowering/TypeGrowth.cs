using Lyric.Sema;

namespace Lyric.Ir.Lowering;

/// <summary>
/// How large a type may be that an instance is made for — of a function or of a type.
///
/// <para>A chain of instances and their count end a runaway whose types grow by a step each time.
/// A type that doubles with every step, <c>mk&lt;(T, T)&gt;</c>, reaches neither: after some thirty
/// instances its name alone is longer than any memory, and the lowering never got to say a word
/// (#1008). So the type itself is bounded, and asked before anything is made of it.</para>
///
/// <para>Both bounds lie far above what was counted in programs of over a hundred thousand lines
/// and in the tests: at most 10 parts and 5 deep. The nesting stands above what the parser reads
/// (192 levels), so no type a program writes is refused for its depth, and above the chain's 128,
/// so a type that grows by one step is still told as the chain it is.</para>
/// </summary>
internal static class TypeGrowth
{
    /// <summary>How many types a type may be written with: <c>(int, Box&lt;string&gt;)</c> has four.</summary>
    public const int MaxParts = 1000;

    /// <summary>How deep types may stand inside one another.</summary>
    public const int MaxNesting = 200;

    /// <summary>Whether one of the types is past a bound. No more than <see cref="MaxParts"/> parts
    /// of it are walked, however large it is.</summary>
    public static bool Exceeded(IEnumerable<LyrType> types)
    {
        foreach (var type in types)
        {
            var left = MaxParts;
            if (!Fits(type, 1, ref left)) return true;
        }
        return false;
    }

    private static bool Fits(LyrType type, int nesting, ref int left)
    {
        if (nesting > MaxNesting || --left < 0) return false;
        return type switch
        {
            AssocOf a => Fits(a.Base, nesting + 1, ref left),
            Optional o => Fits(o.Inner, nesting + 1, ref left),
            ArrayOf a => Fits(a.Element, nesting + 1, ref left),
            SliceOf s => Fits(s.Element, nesting + 1, ref left),
            InlineArrayOf i => Fits(i.Element, nesting + 1, ref left),
            RangeOf r => Fits(r.Element, nesting + 1, ref left),
            CoroutineOf c => Fits(c.Yield, nesting + 1, ref left) && Fits(c.Result, nesting + 1, ref left),
            ThrownSet set => All(set.Members, nesting, ref left),
            TupleOf t => All(t.Elements, nesting, ref left),
            GenericInstance g => All(g.Arguments, nesting, ref left),
            FnType f => All(f.Parameters, nesting, ref left) && Fits(f.Return, nesting + 1, ref left)
                && All(f.Throws, nesting, ref left),
            _ => true,
        };
    }

    private static bool All(IEnumerable<LyrType> children, int nesting, ref int left)
    {
        foreach (var child in children)
            if (!Fits(child, nesting + 1, ref left)) return false;
        return true;
    }

    /// <summary>
    /// The refusal. <paramref name="chain"/> names what was accepted, the first link first: the one
    /// that is too large is left out, its name being what cannot be written down.
    /// </summary>
    public static UnsupportedConstructException Refusal(string name, IReadOnlyList<string> chain, Core.Span span)
    {
        var bounds = $"more than {MaxParts} parts, or types nested more than {MaxNesting} deep";
        if (chain.Count == 0)
            return new UnsupportedConstructException(LoweringDiagnostics.Unending,
                $"a type argument of '{name}' is too large for an instance to be made: it has {bounds}", span,
                "give the parts of it a name of their own, a struct in place of a tuple of tuples");

        var links = chain.Count <= 4
            ? chain.Select(InstanceTable.Shorten)
            : [.. chain.Take(3).Select(InstanceTable.Shorten), $"… {chain.Count - 3} more"];
        return new UnsupportedConstructException(LoweringDiagnostics.Unending,
            "the instantiation does not end: every instance asks for one with a larger type — "
            + $"{string.Join(" → ", links)} → …, up to a type argument of '{name}' with {bounds}", span,
            "a function or a type that uses itself with a type built from its own asks for a new instance at "
            + "every level — give the recursion a type that stays the same");
    }
}
