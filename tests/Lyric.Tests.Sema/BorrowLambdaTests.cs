using Lyric.Compiler;
using Lyric.Core;

namespace Lyric.Tests.Sema;

/// <summary>Lambdas, interfaces and function types under the borrow rules of edition 5.4.</summary>
public class BorrowLambdaTests
{
    private static string[] Codes(string source, string edition)
    {
        var result = SourceCompiler.Check(ScriptSource.FromText("app", source + "\nfn main(): void { }\n"),
            new CompilerOptions { PackageEditions = new Dictionary<string, string> { ["app"] = edition } });
        return result.Diagnostics.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => d.Code).Distinct().ToArray();
    }

    private const string Field = "class B { var f: fn(Slice<int>) -> int, }\n";
    private const string Rows = "class Rows { var held: ?Slice<int> = null, }\n";

    // a lambda's own parameters do not make it borrowed: only what it captures does
    [Theory]
    [InlineData(Field + "fn b1(): B { return B { f = (s: Slice<int>) => s.length() }; }")]
    [InlineData(Field + "fn b1(): B { return B { f = (s) => s.length() }; }")]
    [InlineData(Field + "fn b1(): B { let f = (s: Slice<int>) => s.length(); return B { f = f }; }")]
    [InlineData("class C { var f: fn(fn(int) -> int) -> int, }\nfn c(): C { return C { f = (g: fn(int) -> int) => g(1) }; }")]
    [InlineData("class Bag<T> { var last: ?T = null, fn push(keep x: T): void { this.last = x; } }\nfn p(into: Bag<fn(Slice<int>) -> int>): void { into.push((s: Slice<int>) => s.length()); }")]
    [InlineData(Field + "fn b1(): B { return B { f = (s: Slice<int>) => { let t = s[1..]; return t.length(); } }; }")]
    [InlineData("interface Component { fn id(): int; }\nstruct Target { var n: int, }\nclass Reg<C> { var run: ?fn(Target, C) -> int = null, }\nfn reg<C :: [Component]>(r: Reg<C>): void { r.run = (t: Target, c: C) => t.n + c.id(); }")]
    public void A_lambda_is_not_borrowed_for_its_own_parameters(string source) => Assert.Empty(Codes(source, "5.4"));

    [Theory]
    [InlineData("interface Plain { fn put(row: Slice<int>): void; }\nclass K :: [Plain] { var held: ?Slice<int> = null, fn put(keep row: Slice<int>): void { this.held = row; } }")]
    [InlineData("interface Plain { fn put(row: Slice<int>): void; }\nclass K { var held: ?Slice<int> = null, }\nextend K :: [Plain] { fn put(keep row: Slice<int>): void { this.held = row; } }")]
    [InlineData("fn store(keep row: Slice<int>): void { }\nfn f(): void { let g: fn(Slice<int>) -> void = store; }")]
    [InlineData("fn take(g: fn(Slice<int>) -> void): void { }\nfn store(keep row: Slice<int>): void { }\nfn f(): void { take(store); }")]
    [InlineData("fn take(g: fn(Slice<int>) -> void): void { }\nfn f(): void { take((keep r) => { }); }")]
    public void Asking_more_than_the_signature_promises_is_refused(string source)
    {
        Assert.Equal(source + " | LYR-SEM0246", source + " | " + string.Join(" ", Codes(source, "5.4")));
    }

    [Theory]
    [InlineData("interface Keeps { fn put(keep row: Slice<int>): void; }\nclass K :: [Keeps] { fn put(row: Slice<int>): void { } }")]
    [InlineData("interface Keeps { fn put(keep row: Slice<int>): void; }\nclass K :: [Keeps] { var held: ?Slice<int> = null, fn put(keep row: Slice<int>): void { this.held = row; } }")]
    [InlineData("fn look(row: Slice<int>): void { }\nfn f(): void { let g: fn(keep Slice<int>) -> void = look; }")]
    [InlineData(Rows + "fn each(g: fn(keep Slice<int>) -> void): void { }\nfn f(rows: Rows): void { each((keep r) => { rows.held = r; }); }")]
    [InlineData(Rows + "fn each(g: fn(keep Slice<int>) -> void): void { }\nfn f(rows: Rows): void { each((r) => { rows.held = r; }); }")]
    [InlineData(Rows + "fn each(g: fn(keep Slice<int>) -> void): void { }\nfn f(rows: Rows): void { each { keep r => rows.held = r; }; }")]
    [InlineData("fn f(g: fn(Slice<int>) -> void, xs: Slice<int>): void { g(xs); }")]
    [InlineData("fn f(g: fn(keep Slice<int>) -> void, keep xs: Slice<int>): void { g(xs); }")]
    public void Promising_more_and_keeping_what_the_type_allows_passes(string source) => Assert.Empty(Codes(source, "5.4"));

    private const string Sized = "interface Sized { fn size(): int; }\nstruct Window { var items: Slice<int>, }\nextend Window :: Sized { fn size(): int { return this.items.length(); } }\nfn look(s: Sized): int { return s.size(); }\n";

    // an interface value is followed no further, so a borrowed view does not become one
    [Theory]
    [InlineData(Sized + "fn f(xs: Slice<int>): int { return look(Window { items = xs }); }")]
    [InlineData(Sized + "fn f(g: fn(Sized) -> int, xs: Slice<int>): int { return g(Window { items = xs }); }")]
    public void A_borrowed_view_does_not_become_an_interface_argument(string source)
    {
        Assert.Contains("LYR-SEM0246", Codes(source, "5.4"));
        Assert.DoesNotContain("LYR-SEM0246", Codes(source, "5"));
    }

    [Theory]
    [InlineData(Sized + "fn f(): int { let a = [1, 2]; return look(Window { items = a[..] }); }")]
    public void A_managed_view_becomes_an_interface_argument(string source) => Assert.Empty(Codes(source, "5.4"));

    [Theory]
    [InlineData("fn f(g: fn(keep Slice<int>) -> void, xs: Slice<int>): void { g(xs); }")]
    [InlineData("class H { var sink: fn(keep Slice<int>) -> void, }\nfn f(h: H, xs: Slice<int>): void { h.sink(xs); }")]
    public void A_borrowed_view_does_not_go_to_a_function_that_keeps_it(string source)
    {
        Assert.Equal(source + " | LYR-SEM0246", source + " | " + string.Join(" ", Codes(source, "5.4")));
        Assert.Empty(Codes(source, "5"));
    }
}
