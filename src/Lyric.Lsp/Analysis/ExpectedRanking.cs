using Lyric.Compiler;
using Lyric.Lsp.Protocol;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// Puts the names whose type is the one the position expects ahead of the others, in the order the
/// list has today within each group.
///
/// <para>Whether a name fits is the checker's answer (<see cref="MarkerExpectation"/>): this class
/// only turns it into a sort prefix. Four groups, each one character in front of the sort text the
/// list already has: values of exactly the expected type, values that are accepted for it, names
/// whose call gives one of those, and the rest. Nothing is dropped, and where the position expects
/// nothing a ranking can use there is no ranking and the sort text is untouched.</para>
///
/// <para>The answer is asked of each item once, at the moment the item is made, so a position that
/// expects nothing costs nothing and one that does costs a type read per name.</para>
/// </summary>
internal sealed class ExpectedRanking
{
    private readonly MarkerExpectation _expectation;
    private int _exactLocals;
    private string? _exactLocalLabel;

    private ExpectedRanking(MarkerExpectation expectation) => _expectation = expectation;

    /// <summary>The ranking for the marker's position, or <c>null</c> where it expects nothing usable.</summary>
    public static ExpectedRanking? For(SemanticModel model) =>
        model.Types.Expectation is { } expectation ? new ExpectedRanking(expectation) : null;

    /// <summary>The item with its group in front of its sort text.</summary>
    public CompletionItem Rank(CompletionItem item, Symbol symbol, LyrType? receiver = null, TypeSymbol? owner = null)
    {
        var fit = _expectation.Fit(symbol, receiver, owner);
        if (fit == ExpectedFit.Exact && CompletionProvider.Unwrap(symbol) is LocalSymbol or ParameterSymbol)
        {
            _exactLocals++;
            _exactLocalLabel = item.Label;
        }
        return Prefixed(item, fit);
    }

    /// <summary>An item that has no type to measure — an auto-import — takes the last group.</summary>
    public CompletionItem Rank(CompletionItem item) => Prefixed(item, ExpectedFit.None);

    private static CompletionItem Prefixed(CompletionItem item, ExpectedFit fit)
    {
        var group = fit switch { ExpectedFit.Exact => '0', ExpectedFit.Assignable => '1', ExpectedFit.Callable => '2', _ => '3' };
        return item with { SortText = group + item.SortText };
    }

    /// <summary>
    /// Selects the first item of the list when it is the only local or parameter that fits exactly:
    /// the one name that can be meant. With two of them the editor is not told which.
    /// </summary>
    public void Preselect(List<CompletionItem> items)
    {
        if (_exactLocals != 1 || items.Count == 0) return;

        var first = 0;
        for (var i = 1; i < items.Count; i++)
        {
            var order = string.CompareOrdinal(items[i].SortText, items[first].SortText);
            if (order < 0 || (order == 0 && string.CompareOrdinal(items[i].Label, items[first].Label) < 0)) first = i;
        }
        if (items[first].Label == _exactLocalLabel && items[first].SortText?.StartsWith('0') == true)
            items[first] = items[first] with { Preselect = true };
    }
}
