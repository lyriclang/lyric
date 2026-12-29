using Lyric.Compiler;
using Lyric.Core;

namespace Lyric.Tests.Sema;

/// <summary>The borrow rules of edition 5.4: the same source in both editions.</summary>
public class BorrowTests
{
    private static string[] Codes(string source, string edition)
    {
        var result = SourceCompiler.Check(ScriptSource.FromText("app", source + "\nfn main(): void { }\n"),
            new CompilerOptions { PackageEditions = new Dictionary<string, string> { ["app"] = edition } });
        return result.Diagnostics.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Code).Distinct().ToArray();
    }

    private const string Store = "class Store { var held: Slice<int>, }\n";

    [Theory]
    [InlineData(Store + "fn f(s: Store, xs: Slice<int>): void { s.held = xs; }")]
    [InlineData(Store + "fn f(xs: Slice<int>): Store { return Store { held = xs }; }")]
    [InlineData(Store + "fn f(s: Store, xs: Slice<int>): void { let part = xs[1..2]; s.held = part; }")]
    [InlineData(Store + "fn f(s: Store, xs: Slice<int>): void { s.held = xs[1..]; }")]
    [InlineData(Store + "fn f(s: Store, xs: Slice<int>, n: int): void { var a = s.held; var b = s.held; var i = 0; while (i < n) { s.held = b; b = a; a = xs; i = i + 1; } }")]
    [InlineData(Store + "fn id(xs: Slice<int>): Slice<int> { return xs; }\nfn f(s: Store, xs: Slice<int>): void { s.held = id(xs); }")]
    [InlineData("var last: ?Slice<int> = null;\nfn f(xs: Slice<int>): void { last = xs; }")]
    [InlineData("fn f(xs: Slice<int>, into: Slice<int>[]): void { into[0] = xs; }")]
    [InlineData("fn f(xs: Slice<int>): Slice<int>[] { return [xs]; }")]
    [InlineData("interface Sized { fn size(): int; }\nextend<T> Slice<T> :: Sized { fn size(): int { return this.length(); } }\nfn f(xs: Slice<int>): void { let s: Sized = xs; }")]
    [InlineData("fn hold(keep xs: Slice<int>): void { }\nfn f(xs: Slice<int>): void { hold(xs); }")]
    public void A_borrowed_view_that_would_be_kept_is_refused_from_5_4(string source)
    {
        Assert.Equal(source + " | LYR-SEM0246", source + " | " + string.Join(" ", Codes(source, "5.4")));
        Assert.Empty(Codes(source, "5"));
    }

    [Theory]
    [InlineData("fn f(xs: Slice<int>): Slice<int> { return xs[1..2]; }")]
    [InlineData(Store + "fn f(s: Store, keep xs: Slice<int>): void { s.held = xs; }")]
    [InlineData(Store + "fn f(s: Store, xs: int[]): void { s.held = xs[0..1]; }")]
    [InlineData("fn read(xs: Slice<int>): int { return xs[0]; }\nfn f(xs: Slice<int>): int { let part = xs[0..1]; return read(part); }")]
    public void What_does_not_outlive_the_call_passes(string source) => Assert.Empty(Codes(source, "5.4"));
}
