namespace Lyric.Lsp.Analysis;

/// <summary>
/// What the compile behind one completion or signature-help query cost: its phases in the order
/// they ran, and how many modules the module loader supplied to it. Handed back by the providers
/// so that the caller, which already times the whole request, can say where the time went.
/// </summary>
public sealed record QueryCost(IReadOnlyList<(string Phase, TimeSpan Time)> Phases, int ModulesLoaded)
{
    /// <summary>The phases a query's compile reports, in the order they run; the order the status
    /// lists them in. A phase a compile did not run counts as zero.</summary>
    public static readonly IReadOnlyList<string> PhaseNames = ["std", "read", "parse", "seed", "load", "resolve", "check"];

    /// <summary>The cost of a compile, or <c>null</c> when it did not get as far as a parse.</summary>
    internal static QueryCost? Of(Lyric.Compiler.CompileResult result) =>
        result.Times is { } phases ? new QueryCost(phases, result.ModulesLoaded ?? 0) : null;
}
