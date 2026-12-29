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
    [InlineData("interface Sized { fn size(): int; }\nstruct Window { var items: Slice<int>, }\nextend Window :: Sized { fn size(): int { return this.items.length(); } }\nfn f(xs: Slice<int>): void { let s: Sized = Window { items = xs }; }")]
    [InlineData("fn hold(keep xs: Slice<int>): void { }\nfn f(xs: Slice<int>): void { hold(xs); }")]
    public void A_borrowed_view_that_would_be_kept_is_refused_from_5_4(string source)
    {
        Assert.Equal(source + " | LYR-SEM0246", source + " | " + string.Join(" ", Codes(source, "5.4")));
        Assert.Empty(Codes(source, "5"));
    }

    private const string Holder = "struct Window { var items: Slice<int>, }\nclass Keeper { var window: ?Window = null, }\n";

    [Theory]
    [InlineData(Holder + "fn f(k: Keeper, xs: Slice<int>): void { k.window = Window { items = xs }; }")]
    [InlineData(Holder + "fn f(k: Keeper, w: Window): void { k.window = w; }")]
    [InlineData(Store + "fn f(s: Store, w: (int, Slice<int>)): void { let (n, part) = w; s.held = part; }")]
    [InlineData(Store + "fn f(s: Store, xs: ?Slice<int>): void { if (let part = xs) { s.held = part; } }")]
    [InlineData(Store + Holder + "fn f(s: Store, w: Window): void { s.held = w.items; }")]
    [InlineData(Holder + "fn f(w: Window, out: Window[]): void { out[0] = w; }")]
    [InlineData(Holder + "fn f(&w: Window, xs: Slice<int>): void { w.items = xs; }")]
    [InlineData(Holder + "struct Cursor { var items: Slice<int>, mut fn take(xs: Slice<int>): void { this.items = xs; } }")]
    [InlineData("class Keeper { var run: ?fn() -> int = null, }\nfn f(k: Keeper, xs: Slice<int>): void { k.run = () => xs[0]; }")]
    [InlineData("class Keeper { var run: ?fn() -> int = null, }\nfn f(k: Keeper, run: fn() -> int): void { k.run = run; }")]
    [InlineData("fn hold(keep run: fn() -> int): void { }\nfn f(xs: Slice<int>): void { let n = () => xs[0]; hold(n); }")]
    [InlineData("class Bag<T> { var last: ?T = null, }\nfn hold<T>(b: Bag<T>, x: T): void { b.last = x; }")]
    [InlineData("class Bag<T> { var last: ?T = null, }\nfn hold<T>(b: Bag<T>, keep x: T): void { b.last = x; }\nfn f(b: Bag<Slice<int>>, xs: Slice<int>): void { hold(b, xs); }")]
    [InlineData(Store + "fn each(run: fn(Slice<int>) -> void): void { }\nfn f(s: Store): void { each((row) => { s.held = row; }); }")]
    [InlineData(Store + "fn later(run: fn() -> void): void { }\nfn f(s: Store, xs: Slice<int>): void { later(() => { s.held = xs; }); }")]
    public void What_holds_a_borrowed_view_is_borrowed_from_5_4(string source)
    {
        Assert.Equal(source + " | LYR-SEM0246", source + " | " + string.Join(" ", Codes(source, "5.4")));
        Assert.Empty(Codes(source, "5"));
    }

    [Theory]
    [InlineData("struct Point { var x: int, }\nclass Keeper { var at: ?Point = null, }\nfn f(k: Keeper, p: Point): void { k.at = p; }")]
    [InlineData(Store + "fn f(s: Store, grid: int[][]): void { for (row in grid) { s.held = row; } }")]
    [InlineData("class Keeper { var run: ?fn() -> int = null, }\nfn f(k: Keeper, keep run: fn() -> int): void { k.run = run; }")]
    [InlineData("fn once(run: fn() -> int): int { return run(); }\nfn f(xs: Slice<int>): int { return once(() => xs[0]); }")]
    [InlineData("class Bag<T> { var last: ?T = null, }\nfn hold<T>(b: Bag<T>, keep x: T): void { b.last = x; }\nfn f(b: Bag<int>, n: int): void { hold(b, n); }")]
    [InlineData("class Bag<T> { var last: ?T = null, }\nfn take<T>(b: Bag<T>, xs: T[]): void { b.last = xs[0]; }")]
    [InlineData("class Sum { var total: int = 0, }\nfn each(run: fn(int) -> void): void { }\nfn f(s: Sum): void { each((n) => { s.total = n; }); }")]
    [InlineData("fn one(): int { return 1; }\nclass Keeper { var run: ?fn() -> int = null, }\nfn f(k: Keeper): void { k.run = one; }")]
    public void What_holds_none_passes(string source) => Assert.Empty(Codes(source, "5.4"));

    [Theory]
    [InlineData("fn f(xs: Slice<int>): Slice<int> { return xs[1..2]; }")]
    [InlineData(Store + "fn f(s: Store, keep xs: Slice<int>): void { s.held = xs; }")]
    [InlineData(Store + "fn f(s: Store, xs: int[]): void { s.held = xs[0..1]; }")]
    [InlineData("fn read(xs: Slice<int>): int { return xs[0]; }\nfn f(xs: Slice<int>): int { let part = xs[0..1]; return read(part); }")]
    public void What_does_not_outlive_the_call_passes(string source) => Assert.Empty(Codes(source, "5.4"));
}
