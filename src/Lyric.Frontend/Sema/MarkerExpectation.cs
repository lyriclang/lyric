using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>How a name measures against the type a position expects.</summary>
public enum ExpectedFit
{
    /// <summary>Its type is not what is expected, or says nothing that can be told.</summary>
    None,

    /// <summary>Its type is the expected type.</summary>
    Exact,

    /// <summary>A value of its type is accepted where the expected type stands: a <c>T</c> for a <c>?T</c>, a
    /// type that conforms to the expected interface, an integer that widens.</summary>
    Assignable,

    /// <summary>It is called, and what the call gives is the expected type or is accepted for it.</summary>
    Callable,
}

/// <summary>
/// The type that the position of a query's marker expects, as the checker computed it, and the
/// checker's own answer to whether a symbol's type fits it — the assignability rules are the
/// checker's and are not written down a second time by whoever asks.
/// </summary>
public sealed class MarkerExpectation
{
    private readonly Func<Symbol, LyrType?, TypeSymbol?, ExpectedFit> _fit;

    internal MarkerExpectation(LyrType type, Func<Symbol, LyrType?, TypeSymbol?, ExpectedFit> fit)
    {
        Type = type;
        _fit = fit;
    }

    /// <summary>The expected type.</summary>
    public LyrType Type { get; }

    /// <param name="symbol">The name to weigh.</param>
    /// <param name="receiver">The type a member is read from, whose type arguments its type is in terms of.</param>
    /// <param name="owner">The enum a variant is written after, <c>Color.Red</c>.</param>
    public ExpectedFit Fit(Symbol symbol, LyrType? receiver = null, TypeSymbol? owner = null) => _fit(symbol, receiver, owner);
}
