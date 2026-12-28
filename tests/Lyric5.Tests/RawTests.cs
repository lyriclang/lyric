using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>std.raw</c> keeps its elements in memory the collector does not look into, so a type that
/// holds a reference to an object is refused — however the program comes to ask for it. Through
/// <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class RawTests
{
    private static string Check(string declarations, string body)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", $$"""
            import std.raw { Arena, RawArray, RawList };
            {{declarations}}
            fn main(): void {
                {{body}}
            }

            """));
        var (exit, _, error) = Run("check", "-C", dir);
        return exit == 0 ? "" : error;
    }

    [Theory]
    [InlineData("", "let l = RawList<string>.new();")]
    [InlineData("", "let l = RawArray<string>.new(1);")]
    [InlineData("", "let a = Arena.new(); let l = a.array<string>(1);")]
    [InlineData("", "let a = Arena.new(); let l = a.array<string>(0);")]
    [InlineData("fn make<T>(a: Arena): void { let l = a.array<T>(1); }", "make<string>(Arena.new());")]
    [InlineData("struct P { s: string }", "let l = RawList<P>.new();")]
    [InlineData("class C { x: int }", "let l = RawList<C>.new();")]
    [InlineData("", "let l = RawList<fn() -> int>.new();")]
    [InlineData("", "let l = RawList<?string>.new();")]
    [InlineData("", "let l = RawList<int[]>.new();")]
    [InlineData("", "let l = RawList<List<int>>.new();")]
    [InlineData("", "let l = RawList<(int, string)>.new();")]
    [InlineData("fn make<T>(x: T): void { let l = RawList<T>.new(); l.push(x); }", "let x: string[2] = [\"a\", \"b\"]; make(x);")]
    [InlineData("", "let l = RawList<Slice<int>>.new();")]
    [InlineData("", "let l = RawList<StringView>.new();")]
    [InlineData("", "let l = RawList<Error>.new();")]
    [InlineData("enum E { A(string), B }", "let l = RawList<E>.new();")]
    [InlineData("struct P { a: int, q: Q }\nstruct Q { r: ?R }\nstruct R { s: int[] }", "let l = RawList<P>.new();")]
    [InlineData("interface I { fn f(): int; }", "let l = RawList<I>.new();")]
    // through a second generic declaration, and through a third
    [InlineData("fn make<T>(x: T): void { let l = RawList<T>.new(); l.push(x); }", "make(\"a\");")]
    [InlineData("fn a<T>(x: T): void { b<T>(x); }\nfn b<U>(x: U): void { let l = RawList<U>.new(); l.push(x); }", "a(\"a\");")]
    [InlineData("struct W<T> { list: RawList<T> }\nfn make<T>(x: T): void { let w = W<T> { list = RawList<T>.new() }; w.list.push(x); }", "make(\"a\");")]
    [InlineData("class W<T> { list: RawList<T>, static fn new(): W<T> { return W<T> { list = RawList<T>.new() }; } }", "let w = W<string>.new();")]
    [InlineData("fn make<T>(x: T): void { let l = RawList<?T>.new(); l.push(x); }", "make(\"a\");")]
    [InlineData("fn make<T>(x: T): void { let l = RawList<(int, T)>.new(); l.push((1, x)); }", "make(\"a\");")]
    [InlineData("fn make<T>(x: T): void { let f = () => { let l = RawList<T>.new(); l.push(x); }; f(); }", "make(\"a\");")]
    [InlineData("fn make<T>(x: T): void { let l = RawList<T>.new(); l.push(x); }", "let f: fn(string) -> void = make<string>;")]
    [InlineData("", "let f = RawList<string>.new;")]
    [InlineData("interface H { type It; fn get(): Self.It; }\nstruct S :: [H] { type It = string; fn get(): string { return \"a\"; } }\nfn make<X :: [H]>(x: X): void { let l = RawList<X.It>.new(); l.push(x.get()); }", "make(S { });")]
    [InlineData("interface Make<T> { fn make(x: T): void { let l = RawList<T>.new(); l.push(x); } }\nstruct M :: [Make<string>] { }", "let m = M { }; m.make(\"a\");")]
    public void A_reference_to_an_object_is_refused(string declarations, string body) =>
        Assert.Contains("LYR-SEM0099", Check(declarations, body));

    [Fact]
    public void Values_c_holds_are_taken_without_a_layout_attribute() =>
        Assert.Equal("", Check(
            "struct V { x: float, y: float }\nenum K { A, B }\nfn make<T>(x: T): void { using let l = RawList<T>.new(); l.push(x); }",
            """
            using let a = RawList<V>.new();
            using let b = RawList<(int, float)>.new();
            using let c = RawList<K>.new();
            let four: int[4] = [1, 2, 3, 4];
            make(four);
            """));

    [Fact]
    public void A_body_cannot_keep_the_place_it_was_handed() =>
        Assert.Contains("error", Check(
            "class Keep { var f: ?(fn() -> int) = null }",
            """
            using let l = RawList<int>.new();
            let k = Keep { };
            l.update(0) { &n => k.f = () => n; };
            """));
}
