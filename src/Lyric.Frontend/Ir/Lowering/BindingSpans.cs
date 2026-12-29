using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Ir.Lowering;

/// <summary>
/// Which module binding a place stands in. The bindings of a file do not overlap, so the one that
/// holds a place is the last that begins at or before it.
/// </summary>
internal sealed class BindingSpans
{
    private readonly Dictionary<FileId, (Span Span, GlobalSymbol Symbol)[]> _byFile;

    private BindingSpans(Dictionary<FileId, (Span Span, GlobalSymbol Symbol)[]> byFile) => _byFile = byFile;

    public static BindingSpans Of(IEnumerable<(Span Span, GlobalSymbol Symbol)> bindings) =>
        new(bindings.GroupBy(b => b.Span.File)
            .ToDictionary(g => g.Key, g => g.OrderBy(b => b.Span.Start).ToArray()));

    public GlobalSymbol? Holding(Span place)
    {
        if (!_byFile.TryGetValue(place.File, out var spans)) return null;
        var low = 0;
        var high = spans.Length;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (spans[mid].Span.Start <= place.Start) low = mid + 1;
            else high = mid;
        }
        return low > 0 && place.End <= spans[low - 1].Span.End ? spans[low - 1].Symbol : null;
    }
}
