using Lyric.AST;
using Lyric.Core;
using Lyric.Lsp.Protocol;

namespace Lyric.Lsp.Analysis;

/// <summary>Where a new <c>import</c> goes in a file. One rule for the quick fix and for completion's
/// auto-import, so the two never disagree.</summary>
public static class ImportPlacement
{
    /// <summary>
    /// The start of the line a new import is written on: after the last import of the file; with no
    /// import, after the module header; with no header, after the leading block of <c>//!</c> lines;
    /// otherwise the first line. An import above the module header is a syntax error, and one above
    /// the module's documentation detaches it from the module.
    /// </summary>
    /// <param name="root">The syntax tree of the text <paramref name="sources"/> holds for
    /// <paramref name="file"/>; the position counts in that text.</param>
    public static Position InsertPosition(SourceManager sources, FileId file, Module root)
    {
        var lastImportEnd = -1;
        foreach (var decl in root.Declarations)
        {
            if (decl is ImportDecl && decl.Span.File == file)
                lastImportEnd = Math.Max(lastImportEnd, SpanMapper.ToRange(sources, decl.Span).End.Line + 1);
        }
        if (lastImportEnd >= 0) return At(lastImportEnd);

        if (root.Header is { } header && header.Span.File == file)
            return At(SpanMapper.ToRange(sources, header.Span).End.Line + 1);

        var lines = 0;
        foreach (var line in sources.GetText(file).Split('\n'))
        {
            if (!line.StartsWith("//!", StringComparison.Ordinal)) break;
            lines++;
        }
        return At(lines);

        static Position At(int line) => new() { Line = line, Character = 0 };
    }
}
