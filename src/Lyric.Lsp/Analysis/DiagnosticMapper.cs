using Lyric.Core;
using Lyric.Lsp.Protocol;

namespace Lyric.Lsp.Analysis;

/// <summary>
/// A compiler diagnostic as the editor wants it.
///
/// <para>The span conversion lives in <see cref="SpanMapper"/>, which three features now share.
/// Diagnostics take the WIDENING form: a zero-width squiggle is invisible.</para>
/// </summary>
public static class DiagnosticMapper
{
    /// <summary>
    /// The diagnostics that belong to one file, in the order the compiler sorted them.
    ///
    /// <para>Everything reported against another file is dropped. A diagnostic inside the standard
    /// library is real, but it is not about the document the user has open, and an editor has no
    /// way to show it against a file it did not ask about.</para>
    /// </summary>
    /// <param name="toolVersion">The toolchain's version, which picks the catalog's pages a
    /// diagnostic links to; none without it.</param>
    public static List<LspDiagnostic> ForFile(
        SourceManager sources,
        IEnumerable<Diagnostic> diagnostics,
        FileId file,
        string? toolVersion = null)
    {
        var mapped = new List<LspDiagnostic>();
        foreach (var diagnostic in diagnostics)
        {
            var resolved = ResolveOrigin(sources, diagnostic);
            if (resolved.Span.File != file) continue;
            mapped.Add(Map(sources, resolved, toolVersion));
        }
        return mapped;
    }

    /// <summary>
    /// The file a compile read a given path into, or <see cref="FileId.None"/> when it never got
    /// that far.
    ///
    /// <para>Asked by path rather than assumed to be the first file: that the entry source is
    /// registered first is true of today's pipeline and is not a promise it makes. A wrong answer
    /// here would not fail — it would attribute the standard library's diagnostics to the user's
    /// document.</para>
    /// </summary>
    public static FileId FindFile(SourceManager sources, string path)
    {
        for (var i = 1; i <= sources.FileCount; i++)
        {
            var id = new FileId(i);
            if (Documents.DocumentUri.PathComparer.Equals(sources.GetPath(id), path)) return id;
        }
        return FileId.None;
    }

    public static LspDiagnostic Map(SourceManager sources, Diagnostic diagnostic, string? toolVersion = null)
    {
        diagnostic = ResolveOrigin(sources, diagnostic);
        return new()
        {
            // the code's page in the catalog, of this toolchain's version, as 'lyric explain' names it
            CodeDescription = toolVersion is not null && DiagnosticCatalog.Entries.ContainsKey(diagnostic.Code)
                ? new CodeDescription { Href = DiagnosticCatalog.PageUrl(diagnostic.Code, toolVersion) }
                : null,
            Range = SpanMapper.ToVisibleRange(sources, diagnostic.Span),
            Severity = ToSeverity(diagnostic.Severity),
            Code = diagnostic.Code,
            Message = diagnostic.Message,
            RelatedInformation = MapNotes(sources, diagnostic),
            Tags = TagsFor(diagnostic.Code),
        };
    }

    private static Diagnostic ResolveOrigin(SourceManager sources, Diagnostic diagnostic)
    {
        if (!diagnostic.Span.File.IsValid || sources.OriginOf(diagnostic.Span.File) is null)
            return diagnostic;

        var chain = new List<DiagnosticNote>();
        var current = diagnostic;
        while (current.Span.File.IsValid && sources.OriginOf(current.Span.File) is { } origin)
        {
            var text = sources.GetText(current.Span.File);
            var start = Math.Clamp(current.Span.Start, 0, text.Length);
            var end = Math.Clamp(current.Span.End, start, text.Length);
            var line = sources.LocateStart(new Span(current.Span.File, start, end)).Line;
            chain.Add(new($"synthesized as: {sources.GetLineText(current.Span.File, line).Trim()}"));
            if (origin.Notes is { } carried) chain.AddRange(carried);
            current = current with { Span = origin.At, Message = $"{origin.Label}: {current.Message}" };
        }
        if (current.Notes is { } own) chain.AddRange(own);
        return current with { Notes = chain };
    }

    /// <summary>
    /// The presentation a code asks for: unused and unreachable code fades, the deprecated
    /// instance form is struck through. By CODE rather than by a flag on the diagnostic — the
    /// severity catalogue rule again: what a code means includes how it is drawn.
    /// </summary>
    private static IReadOnlyList<LspDiagnosticTag>? TagsFor(string code) => code switch
    {
        "LYR-SEM0071" or "LYR-SEM0072" or "LYR-SEM0073" or "LYR-SEM0077"
            or "LYR-SEM0103" or "LYR-SEM0104" or "LYR-SEM0112" or "LYR-SEM0139" or "LYR-SEM0171" or "LYR-SEM0180"
            or "LYR-SEM0198" or "LYR-SEM0199" or "LYR-SEM0200" or "LYR-SEM0201" or "LYR-SEM0218"
            or "LYR-SEM0234" => [LspDiagnosticTag.Unnecessary],
        // SEM0074 carried the tag while it was the deprecation warning; since 2.0 it is a plain
        // error and needs no strikethrough.
        "LYR-SEM0076" => [LspDiagnosticTag.Deprecated],
        _ => null,
    };

    /// <summary>
    /// The secondary labels and the notes as the protocol's related information, the labels first.
    /// A note without a place of its own is anchored at the diagnostic — the protocol requires a
    /// location, and the diagnostic's own is the honest one.
    /// </summary>
    private static IReadOnlyList<LspDiagnosticRelatedInformation>? MapNotes(
        SourceManager sources, Diagnostic diagnostic)
    {
        var notes = new List<DiagnosticNote>();
        // what the text renderer writes under the primary span: the protocol has no place for it, so it is
        // the first entry, anchored at the diagnostic itself
        if (diagnostic.PrimaryLabel is { } primary) notes.Add(new DiagnosticNote(diagnostic.Span, primary));
        foreach (var label in diagnostic.Labels ?? []) notes.Add(new DiagnosticNote(label.Span, label.Label));
        notes.AddRange(diagnostic.Notes ?? []);
        if (notes.Count == 0) return null;

        var mapped = new List<LspDiagnosticRelatedInformation>(notes.Count);
        foreach (var note in notes)
        {
            var location = note.Location.File.IsValid ? note.Location : diagnostic.Span;
            while (location.File.IsValid && sources.OriginOf(location.File) is { } origin)
                location = origin.At;
            mapped.Add(new LspDiagnosticRelatedInformation
            {
                Location = new Location
                {
                    Uri = Documents.DocumentUri.FromFilePath(sources.GetPath(location.File)),
                    Range = SpanMapper.ToVisibleRange(sources, location),
                },
                Message = note.Message,
            });
        }
        return mapped;
    }

    private static LspSeverity ToSeverity(Severity severity) => severity switch
    {
        Severity.Error => LspSeverity.Error,
        Severity.Warning => LspSeverity.Warning,
        Severity.Hint => LspSeverity.Hint,

        // Total over today's severities. A new one is a decision about how an editor should draw
        // it, and a default that guessed 'Information' would make that decision silently.
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity,
            "no protocol severity for this compiler severity"),
    };
}
