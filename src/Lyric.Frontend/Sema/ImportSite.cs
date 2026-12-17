using Lyric.AST;
using Lyric.Core;

namespace Lyric.Sema;

/// <summary>
/// Where a new <c>import</c> is written in a file, for the compiler's own repairs and for the
/// editor's quick fix and auto-import, so that they never disagree: after the last import; with no
/// import, after the module header; with no header, after the leading block of <c>//!</c> lines;
/// otherwise at the top. An import above the module header is a syntax error, and one above the
/// module's documentation detaches it from the module.
/// </summary>
public static class ImportSite
{
    /// <summary>The offset of the start of the line a new import goes on, and what has to precede it
    /// when that offset is the end of a text whose last line has no line break.</summary>
    public static (int Offset, string Lead) Of(string text, FileId file, Module root)
    {
        var after = -1;
        foreach (var decl in root.Declarations)
            if (decl is ImportDecl && decl.Span.File == file)
                after = Math.Max(after, decl.Span.End);
        if (after < 0 && root.Header is { } header && header.Span.File == file)
            after = header.Span.End;

        int offset;
        if (after >= 0)
        {
            var newline = text.IndexOf('\n', Math.Min(after, text.Length));
            offset = newline < 0 ? text.Length : newline + 1;
        }
        else
        {
            offset = 0;
            while (offset < text.Length && string.CompareOrdinal(text, offset, "//!", 0, 3) == 0)
            {
                var newline = text.IndexOf('\n', offset);
                if (newline < 0) { offset = text.Length; break; }
                offset = newline + 1;
            }
        }
        var lead = offset > 0 && offset == text.Length && text[offset - 1] != '\n' ? LineBreak(text) : "";
        return (offset, lead);
    }

    /// <summary>The line break the file uses, so a new line does not mix two.</summary>
    public static string LineBreak(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>The edit that writes <c>import M;</c> in the file; <c>null</c> where the text is not
    /// the one the tree was made from.</summary>
    public static Replacement? Import(SourceManager sources, Module root, string module, Applicability applicability)
    {
        var file = root.Span.File;
        if (!file.IsValid) return null;
        var text = sources.GetText(file);
        var (offset, lead) = Of(text, file, root);
        if (offset > text.Length) return null;
        var lineBreak = LineBreak(text);
        return new Replacement(new Span(file, offset, offset), $"{lead}import {module};{lineBreak}", applicability);
    }
}
