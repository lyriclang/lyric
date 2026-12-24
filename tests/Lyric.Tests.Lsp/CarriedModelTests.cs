using System.Diagnostics;
using System.Text.Json;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Analysis;
using Lyric.Sema;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The editor's answers from the model the last edit's check went on with, against the answers it gives now, from a check of the
/// whole text: completion after <c>x.</c>, signature help in an open call, hover on a line below the broken one. The text is
/// broken at most of these; where it is broken in a function body, the edit is taken in place.
/// </summary>
public sealed class CarriedModelTests
{
    private const string Marker = "__lyric_completion__";

    private const string Healthy =
        "struct P { x: int, y: int }\n"
        + "fn f(a: int, b: int): int { return a + b; }\n"
        + "fn main(): int {\n"
        + "    let p = P { x = 1, y = 2 };\n"
        + "    let n = f(1, 2);\n"
        + "    return n + p.x;\n"
        + "}\n";

    private static string Path_() => Path.Combine(AppContext.BaseDirectory, "carried.lyr");

    /// <summary>The program as the last check left it, and the check of an edit of it taken in place.</summary>
    private static (SemanticModel Model, IncrementalResult Result, FileId File, SourceManager Sources, TimeSpan Took) Carry(string edited)
    {
        var path = Path_();
        var seed = Single.Check(path, Healthy);
        Assert.NotNull(seed.Model);
        var compilation = seed.Model.Compilation;
        var entry = compilation.Entry!;
        var clock = Stopwatch.StartNew();
        var r = IncrementalCheck.Apply(compilation, seed.Model.Binding, seed.Diagnostics, seed.Model.Types, entry, edited, "t");
        var took = clock.Elapsed;
        Assert.True(r.Done, r.Fallback);
        var model = new SemanticModel(compilation, compilation.AstOf(entry), seed.Model.Binding, r.Types);
        return (model, r, DiagnosticMapper.FindFile(seed.Sources, path), seed.Sources, took);
    }

    [Fact]
    public void Completion_after_a_dot_is_what_the_check_of_the_whole_text_gives()
    {
        var text = Healthy.Replace("return n + p.x;", "return n + p.;");
        var offset = text.IndexOf("p.;", StringComparison.Ordinal) + 2;
        var path = Path_();
        var clock = Stopwatch.StartNew();
        var today = CompletionProvider.At(path, text, offset, Single.Options(path));
        var todayTook = clock.Elapsed;
        Assert.NotNull(today);

        var (model, _, file, _, took) = Carry(text.Insert(offset, Marker));
        clock.Restart();
        var carried = CompletionProvider.AtModel(model, file, text, offset, Single.Options(path));
        var asked = clock.Elapsed;
        Assert.NotNull(carried);
        Assert.Contains(today, i => i.Label == "x");
        Assert.Equal(today.Select(i => i.Label), carried.Select(i => i.Label));
        Assert.Equal(JsonSerializer.Serialize(today), JsonSerializer.Serialize(carried));
        Console.WriteLine($"completion after a dot: today {todayTook.TotalMilliseconds:F0} ms; carried: edit {took.TotalMilliseconds:F0} ms + question {asked.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void Signature_help_in_an_open_call_is_what_the_check_of_the_whole_text_gives()
    {
        var text = Healthy.Replace("f(1, 2);", "f(1, \n    let q = 1;");
        var offset = text.IndexOf("f(1, ", StringComparison.Ordinal) + "f(1, ".Length;
        var path = Path_();
        var clock = Stopwatch.StartNew();
        var today = SignatureHelpProvider.At(path, text, offset, Single.Options(path));
        var todayTook = clock.Elapsed;
        Assert.NotNull(today);

        var (model, result, file, sources, took) = Carry(text);
        Assert.NotEmpty(result.ReaderMessages);
        clock.Restart();
        var carried = SignatureHelpProvider.AtModel(model, sources, file, text, offset);
        var asked = clock.Elapsed;
        Assert.NotNull(carried);
        Assert.Equal(JsonSerializer.Serialize(today), JsonSerializer.Serialize(carried));
        Console.WriteLine($"signature help in an open call: today {todayTook.TotalMilliseconds:F0} ms; carried: edit {took.TotalMilliseconds:F0} ms + question {asked.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void Hover_below_a_broken_line_is_what_the_check_of_the_whole_text_gives()
    {
        var text = Healthy.Replace("let n = f(1, 2);", "let n = f(1, 2) +;");
        var offset = text.IndexOf("return n", StringComparison.Ordinal) + "return ".Length;
        var path = Path_();
        var clock = Stopwatch.StartNew();
        var whole = Single.Check(path, text);
        var todayModel = whole.Model;
        Assert.NotNull(todayModel);
        var today = HoverProvider.At(todayModel, todayModel.Entry, DiagnosticMapper.FindFile(whole.Sources, path), offset);
        var todayTook = clock.Elapsed;
        Assert.NotNull(today);

        var (model, result, file, _, took) = Carry(text);
        Assert.NotEmpty(result.ReaderMessages);
        clock.Restart();
        var carried = HoverProvider.At(model, model.Entry, file, offset);
        var asked = clock.Elapsed;
        Assert.NotNull(carried);
        Assert.Equal(today.Markdown, carried.Markdown);
        Console.WriteLine($"hover below a broken line: today {todayTook.TotalMilliseconds:F0} ms; carried: edit {took.TotalMilliseconds:F0} ms + question {asked.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void A_stray_brace_outside_a_body_is_said_at_once_and_the_rest_is_what_the_last_healthy_check_knew()
    {
        // case (b): the declarations differ, so there is no swap; the reader's messages come out of the edit alone and the model stays
        var path = Path_();
        var seed = Single.Check(path, Healthy);
        Assert.NotNull(seed.Model);
        var compilation = seed.Model.Compilation;
        var entry = compilation.Entry!;
        var broken = Healthy.Replace("fn f(a: int, b: int): int { return a + b; }\n", "fn f(a: int, b: int): int { return a + b; }\n}\n");
        var clock = Stopwatch.StartNew();
        var r = IncrementalCheck.Apply(compilation, seed.Model.Binding, seed.Diagnostics, seed.Model.Types, entry, broken, "t");
        var took = clock.Elapsed;
        Assert.False(r.Done);
        Assert.NotNull(r.Fallback);
        Assert.NotEmpty(r.ReaderMessages);

        // hover on the name of 'f', above the break: what the model of the last healthy text says is what the whole check of the broken text says
        var offset = Healthy.IndexOf("fn f(", StringComparison.Ordinal) + 3;
        var file = DiagnosticMapper.FindFile(seed.Sources, path);
        var carried = HoverProvider.At(seed.Model, seed.Model.Entry, file, offset);
        var whole = Single.Check(path, broken);
        Assert.NotNull(whole.Model);
        var today = HoverProvider.At(whole.Model, whole.Model.Entry, DiagnosticMapper.FindFile(whole.Sources, path), offset);
        Assert.NotNull(carried);
        Assert.NotNull(today);
        Assert.Equal(today.Markdown, carried.Markdown);
        Console.WriteLine($"a stray brace: the reader's messages in {took.TotalMilliseconds:F0} ms");
    }
}
