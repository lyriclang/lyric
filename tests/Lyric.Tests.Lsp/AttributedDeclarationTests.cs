using Lyric.Compiler;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;

namespace Lyric.Tests.Lsp;

/// <summary>The editor on a declaration with an attribute group: its doc comment is the one above
/// the group, its signature and its fold begin at its own line.</summary>
public sealed class AttributedDeclarationTests
{
    private const string Program =
        "/// Doubles what it is given.\n"
        + "@[\n"
        + "    Allow(\"unused\"),\n"
        + "    Allow(\"naming\"),\n"
        + "]\n"
        + "fn Twice(n: int): int {\n"
        + "    return n * 2;\n"
        + "}\n"
        + "\n"
        + "fn main(): int {\n"
        + "    return Twice(2);\n"
        + "}\n";

    private static readonly string File = Path.Combine(AppContext.BaseDirectory, "attributed.lyr");

    private static readonly int Call = Program.LastIndexOf("Twice(2)", StringComparison.Ordinal);

    [Fact]
    public void Hover_shows_the_signature_without_the_group_and_the_comment_above_it()
    {
        var result = Single.Check(File, Program);
        var found = HoverProvider.At(result.Model!, result.Model!.Entry, DiagnosticMapper.FindFile(result.Sources, File), Call + 1);
        Assert.NotNull(found);
        Assert.Contains("fn Twice(n: int): int", found.Markdown);
        Assert.Contains("Doubles what it is given.", found.Markdown);
        Assert.DoesNotContain("Allow", found.Markdown);
    }

    [Fact]
    public void Signature_help_carries_the_comment_above_the_group()
    {
        var help = SignatureHelpProvider.At(File, Program, Call + "Twice(".Length, Single.Options(File));
        Assert.NotNull(help);
        Assert.Contains("Doubles what it is given.", help.Signatures[0].Documentation?.Value);
    }

    [Fact]
    public void The_fold_of_a_declaration_begins_at_its_own_line()
    {
        var result = Single.Check(File, Program);
        var folds = FoldingProvider.Of(result.Model!.Entry, DiagnosticMapper.FindFile(result.Sources, File), result.Sources);
        Assert.Contains(folds, fold => fold.StartLine == 5);
        Assert.DoesNotContain(folds, fold => fold.StartLine == 1);
    }
}
