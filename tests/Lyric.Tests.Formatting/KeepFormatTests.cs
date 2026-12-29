using Lyric.Core;
using Lyric.Formatting;

namespace Lyric.Tests.Formatting;

/// <summary><c>keep</c> in a signature: before a parameter's name, and after the return type
/// before <c>throws</c>. Elsewhere it stays a name.</summary>
public class KeepFormatTests
{
    private static string Format(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("<test>", source);
        var de = new DiagnosticEngine(sm);
        var formatted = Formatter.Format(sm, id, de);
        Assert.False(de.HasErrors, "the test source did not parse");
        return formatted!;
    }

    [Theory]
    [InlineData("fn f(keep xs: Slice<int>, ys: int): void { }")]
    [InlineData("fn f(keep &x: int): void { }")]
    [InlineData("fn f(keep: int): int {\n    return keep;\n}")]
    [InlineData("class C {\n    fn view(): Slice<int> keep this throws E { }\n}")]
    [InlineData("fn toList<T>(xs: T): List<T> keep T throws ParseError;")]
    [InlineData("class C {\n    fn both(x: T): void keep [this, T] { }\n}")]
    [InlineData("fn keep(x: int): void {\n    keep(x);\n}")]
    public void A_signature_with_keep_reads_and_writes_back_the_same(string source) =>
        Assert.Equal(source + "\n", Format(source + "\n"));

    [Fact]
    public void Brackets_around_one_kept_thing_are_dropped() =>
        Assert.Equal("fn f(x: T): U keep T;\n", Format("fn f(x:T):U keep [T];\n"));

    [Theory]
    [InlineData("fn f(xs: Slice<mut int>): void {\n    let l = List<Slice<mut int>>.new();\n    let b = Box<Slice<mut int>> { v = xs };\n    make<Slice<mut int>>(xs);\n}")]
    public void A_writing_view_writes_back_as_written(string source) =>
        Assert.Equal(source + "\n", Format(source + "\n"));
}
