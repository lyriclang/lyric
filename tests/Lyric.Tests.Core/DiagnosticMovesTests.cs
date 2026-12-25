using Lyric.Core;
using Xunit;

namespace Lyric.Tests.Core;

public sealed class DiagnosticMovesTests
{
    private static (DiagnosticEngine Engine, FileId File) Make()
    {
        var sources = new SourceManager();
        var file = sources.AddVirtual("a.lyr", new string('x', 400));
        return (new DiagnosticEngine(sources) { Layer = "warnings" }, file);
    }

    [Fact]
    public void A_message_after_the_changed_stretch_is_moved_with_its_notes_and_the_text_of_its_fix()
    {
        var (engine, file) = Make();
        var fix = new Replacement(new Span(file, 210, 214), "_zz", Applicability.Safe);
        var note = new DiagnosticNote(new Span(file, 300, 310), "declared here");
        engine.Report(new Diagnostic("LYR-W1", Severity.Warning, new Span(file, 200, 220), "unused", [note, DiagnosticNote.Suggest("rename", fix)]));
        Assert.Equal(1, engine.Diagnostics.Count);
        var aside = engine.Detach(["warnings"]);
        Assert.Empty(engine.Diagnostics);
        Assert.Equal(0, aside.Move(file, 10, 20, 7));
        engine.Reattach(aside);
        var moved = engine.Diagnostics[0];
        Assert.Equal(207, moved.Span.Start);
        Assert.Equal(227, moved.Span.End);
        Assert.Equal(300 + 7, moved.Notes![0].Location.Start);
        Assert.Equal(217, moved.Notes![1].Fix!.Value.Span.Start);
    }

    [Fact]
    public void A_message_with_a_place_in_the_changed_stretch_goes_and_one_before_it_stays()
    {
        var (engine, file) = Make();
        engine.Report(new Diagnostic("LYR-W1", Severity.Warning, new Span(file, 2, 5), "before"));
        engine.Report(new Diagnostic("LYR-W2", Severity.Warning, new Span(file, 15, 18), "inside"));
        var aside = engine.Detach(["warnings"]);
        Assert.Equal(1, aside.Move(file, 10, 20, 3));
        engine.Reattach(aside);
        Assert.Equal("before", Assert.Single(engine.Diagnostics).Message);
        Assert.Equal(2, engine.Diagnostics[0].Span.Start);
    }
}
