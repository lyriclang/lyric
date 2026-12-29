using Lyric.Compiler;
using Lyric.Core;

namespace Lyric.Tests.Sema;

/// <summary><c>Slice&lt;T&gt;</c> only reads from edition 5.4, <c>Slice&lt;mut T&gt;</c> writes:
/// the same source in both editions.</summary>
public class SliceMutTests
{
    private static string[] Codes(string source, string edition)
    {
        var result = SourceCompiler.Check(ScriptSource.FromText("app", source + "\nfn main(): void { }\n"),
            new CompilerOptions { PackageEditions = new Dictionary<string, string> { ["app"] = edition } });
        return result.Diagnostics.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Code).Distinct().ToArray();
    }

    private const string Writer = "fn zero(xs: Slice<mut int>): void { xs[0] = 0; }\n";

    // refused in 5.4; edition 5 knows no 'mut' here, so these are written without it
    [Theory]
    [InlineData("fn f(xs: Slice<int>): void { xs[0] = 1; }", "LYR-SEM0019")]
    [InlineData("fn f(xs: Slice<int>): void { xs[0] += 1; }", "LYR-SEM0019")]
    [InlineData("fn f(xs: Slice<int>): void { let part = xs[1..]; part[0] = 1; }", "LYR-SEM0019")]
    [InlineData("struct P { var n: int, }\nfn f(xs: Slice<P>): void { xs[0].n = 1; }", "LYR-SEM0019")]
    [InlineData("fn set(&n: int): void { n = 1; }\nfn f(xs: Slice<int>): void { set(&xs[0]); }", "LYR-SEM0156")]
    public void Writing_through_a_view_without_mut_is_refused_from_5_4(string source, string code)
    {
        Assert.Contains(code, Codes(source, "5.4"));
        Assert.Empty(Codes(source, "5"));
    }

    [Theory]
    [InlineData(Writer + "fn f(xs: Slice<int>): void { zero(xs); }")]
    [InlineData(Writer + "fn f(xs: Slice<int>): void { zero(xs[1..]); }")]
    [InlineData(Writer + "fn f(xs: Slice<int>): void { let part: Slice<mut int> = xs; }")]
    [InlineData(Writer + "fn f(xs: Slice<int>): Slice<mut int> { return xs; }")]
    [InlineData(Writer + "struct W { var items: Slice<mut int>, }\nfn f(xs: Slice<int>): W { return W { items = xs }; }")]
    public void A_view_without_mut_does_not_become_one_with_it(string source) =>
        Assert.Contains("LYR-SEM0247", Codes(source, "5.4"));

    [Theory]
    [InlineData(Writer + "fn f(xs: Slice<mut int>): void { zero(xs); zero(xs[1..]); xs[0] += 1; }")]
    [InlineData(Writer + "fn f(): void { let a = [2, 1]; zero(a); zero(a[1..]); let v = a[..]; v[0] = 1; }")]
    [InlineData("fn sum(xs: Slice<int>): int { return xs.length() + xs[0]; }\nfn f(xs: Slice<mut int>): int { let all: int[] = [1]; return sum(xs) + sum(all); }")]
    [InlineData("fn head(xs: Slice<mut int>): Slice<int> { return xs; }")]
    public void What_only_reads_or_has_mut_passes(string source) => Assert.Empty(Codes(source, "5.4"));

    // what 'lyric fix --edition' writes has to build where the edition is not yet set
    [Fact]
    public void Edition_5_takes_mut_and_means_nothing_else_by_it() =>
        Assert.Empty(Codes(Writer + "fn f(xs: Slice<int>): void { zero(xs); xs[0] = 1; }", "5"));

    [Theory]
    [InlineData("class Bag<T> { }\nfn f(b: Bag<mut int>): void { }", "5")]
    [InlineData("class Bag<T> { }\nfn f(b: Bag<mut int>): void { }", "5.4")]
    public void Mut_stands_in_a_slice_alone(string source, string edition) =>
        Assert.Equal(["LYR-SEM0247"], Codes(source, edition));
}
