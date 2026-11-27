using Lyric.Core;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The compiler diagnostic as the protocol wants it: four severities, and the notes as related
/// information. Tested against the mapper directly — the harness tests prove delivery, this one
/// proves the shape.
/// </summary>
public sealed class DiagnosticMappingTests
{
    [Fact]
    public void Every_severity_has_a_protocol_severity()
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("map.lyr", "abcdef");
        var de = new DiagnosticEngine(sm);
        de.Report("E", Severity.Error,   new Span(id, 0, 1), "");
        de.Report("W", Severity.Warning, new Span(id, 1, 2), "");
        de.Report("H", Severity.Hint,    new Span(id, 3, 4), "");

        var mapped = DiagnosticMapper.ForFile(sm, de.SortedSnapshot(), id);

        Assert.Equal(
            [LspSeverity.Error, LspSeverity.Warning, LspSeverity.Hint],
            mapped.Select(d => d.Severity));
    }

    [Fact]
    public void A_note_with_a_place_becomes_related_information_there()
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("map.lyr", "let x = 1;\nlet x = 2;");
        var de = new DiagnosticEngine(sm);
        de.Report("D", Severity.Error, new Span(id, 15, 16), "'x' is already defined",
            new DiagnosticNote(new Span(id, 4, 5), "previous definition"));

        var mapped = Assert.Single(DiagnosticMapper.ForFile(sm, de.SortedSnapshot(), id));
        var related = Assert.Single(mapped.RelatedInformation!);

        Assert.Equal("previous definition", related.Message);
        Assert.Equal(DocumentUri.FromFilePath("map.lyr"), related.Location.Uri);
        Assert.Equal(0, related.Location.Range.Start.Line);
        Assert.Equal(4, related.Location.Range.Start.Character);
    }

    /// <summary>A labelled secondary place (11 G1, M12a S1) is related information too, before the
    /// notes: the label is what the editor shows there.</summary>
    [Fact]
    public void A_label_becomes_related_information_before_the_notes()
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("map.lyr", "let x = 1;\nlet x = 2;");
        var de = new DiagnosticEngine(sm);
        de.Report(new Diagnostic("D", Severity.Error, new Span(id, 15, 16), "'x' is already defined",
            [new DiagnosticNote("rename one of them")])
        {
            Labels = [new LabeledSpan(new Span(id, 4, 5), "first defined here")],
        });

        var mapped = Assert.Single(DiagnosticMapper.ForFile(sm, de.SortedSnapshot(), id));

        Assert.Equal(["first defined here", "rename one of them"], mapped.RelatedInformation!.Select(r => r.Message));
        Assert.Equal(4, mapped.RelatedInformation![0].Location.Range.Start.Character);
    }

    [Fact]
    public void A_note_without_a_place_is_anchored_at_the_diagnostic()
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("map.lyr", "abc");
        var de = new DiagnosticEngine(sm);
        de.Report("X", Severity.Error, new Span(id, 1, 2), "msg",
            new DiagnosticNote("try an annotation"));

        var mapped = Assert.Single(DiagnosticMapper.ForFile(sm, de.SortedSnapshot(), id));
        var related = Assert.Single(mapped.RelatedInformation!);

        Assert.Equal(mapped.Range, related.Location.Range);
    }

    [Fact]
    public void Unused_and_unreachable_codes_carry_the_unnecessary_tag()
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("map.lyr", "abcdef");
        var de = new DiagnosticEngine(sm);
        // SEM0074 lost its Deprecated tag with 2.0: it is a plain error now, and an error with
        // strikethrough would read as "still works, just frowned upon".
        de.Report("LYR-SEM0071", Severity.Warning, new Span(id, 0, 1), "unused");
        de.Report("LYR-SEM0073", Severity.Warning, new Span(id, 1, 2), "unreachable");
        de.Report("LYR-SEM0076", Severity.Warning, new Span(id, 2, 3), "deprecated form");
        de.Report("LYR-SEM0074", Severity.Error,   new Span(id, 3, 4), "static extension");
        de.Report("LYR-SEM0077", Severity.Warning, new Span(id, 0, 1), "shadow");
        de.Report("LYR-SEM0104", Severity.Warning, new Span(id, 0, 1), "unused label");
        de.Report("LYR-SEM0112", Severity.Warning, new Span(id, 0, 1), "unreachable pattern");
        de.Report("LYR-SEM0171", Severity.Warning, new Span(id, 0, 1), "unused result");
        de.Report("LYR-SEM0234", Severity.Warning, new Span(id, 0, 1), "unused");

        var mapped = DiagnosticMapper.ForFile(sm, de.SortedSnapshot(), id);

        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[0].Tags);
        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[1].Tags);
        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[2].Tags);
        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[3].Tags);
        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[4].Tags);
        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[5].Tags);
        Assert.Equal([LspDiagnosticTag.Unnecessary], mapped[6].Tags);
        Assert.Equal([LspDiagnosticTag.Deprecated], mapped[7].Tags);
        Assert.Null(mapped[8].Tags);
    }

    [Fact]
    public void Macro_virtual_file_diagnostics_map_back_to_real_source_file()
    {
        var sm = new SourceManager();
        var userFile = sm.AddVirtual("user.lyr", "@myMacro\nfn main(): void { }");
        var macroFile = sm.AddSynthesized("<expansion of @myMacro>", "fn broken(): void {\n    let x: int = \"bad\";\n}",
            new Span(userFile, 0, 8), "in the expansion of '@myMacro'");

        var diag = new Diagnostic("LYR-SEM0001", Severity.Error, new Span(macroFile, 24, 30), "type mismatch");
        var mapped = Assert.Single(DiagnosticMapper.ForFile(sm, [diag], userFile));

        Assert.Equal("LYR-SEM0001", mapped.Code);
        Assert.Contains("in the expansion of '@myMacro': type mismatch", mapped.Message);
        Assert.Equal(0, mapped.Range.Start.Line);
        Assert.Equal(0, mapped.Range.Start.Character);
        Assert.Equal(8, mapped.Range.End.Character);
    }

    [Fact]
    public void A_note_free_diagnostic_carries_no_related_information()
    {
        // null rather than empty: the serializer omits the key, and the wire stays what it was
        // before notes existed.
        var sm = new SourceManager();
        var id = sm.AddVirtual("map.lyr", "abc");
        var de = new DiagnosticEngine(sm);
        de.Report("X", Severity.Error, new Span(id, 0, 1), "msg");

        var mapped = Assert.Single(DiagnosticMapper.ForFile(sm, de.SortedSnapshot(), id));
        Assert.Null(mapped.RelatedInformation);
    }
}
