using Lyric.Ir;
using System.Text.RegularExpressions;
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

    [Theory]
    [InlineData("let l = RawList<P>.new(); l[0].x = 1;")]
    [InlineData("let l = RawArray<P>.new(1); l[0].x = 1;")]
    [InlineData("let a = Arena.new(); let l = a.array<P>(1); l[0].x = 1;")]
    public void A_field_of_an_element_is_not_written_through_brackets(string body)
    {
        var said = Check("@Layout(C)\nstruct P { var x: int }", body);
        Assert.Contains("error", said);
        Assert.Contains("update", said);
    }

    // A get and a set take no loan: what another thread lets go of is freed once every thread has
    // stopped for the collector. That holds only while a thread cannot stop between the check of
    // the length and the access, so the C of such a function must have no poll and no call after
    // its entry — a call may stop at the callee's entry — but the panic that does not return.
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void Nothing_stops_between_the_check_and_the_access(string profile)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.raw { Arena, ArenaArray, RawArray, RawList };
            struct P { x: int, y: int }
            @NoInline
            fn probeList(a: RawList<P>): void { let p = a.get(1); a.set(0, p); a[0] = a[^1]; }
            @NoInline
            fn probeArray(a: RawArray<P>): void { let p = a.get(1); a.set(0, p); a[0] = a[^1]; }
            @NoInline
            fn probeArena(a: ArenaArray<P>): void { let p = a.get(1); a.set(0, p); a[0] = a[^1]; }
            fn main(): void {
                using let l = RawList<P>.new();
                l.push(P { x = 1, y = 2 });
                l.push(P { x = 3, y = 4 });
                probeList(l);
                using let r = RawArray<P>.new(2);
                probeArray(r);
                using let arena = Arena.new();
                probeArena(arena.array<P>(2));
            }

            """));
        var (exit, _, error) = Run("build", "-C", dir, "--profile", profile);
        Assert.True(exit == 0, error);

        var bodies = new Dictionary<string, string>();
        foreach (var unit in Directory.GetFiles(Path.Combine(dir, "out", "cache", "units"), "*.c"))
        {
            var text = File.ReadAllText(unit).Replace("\r\n", "\n");
            foreach (Match m in Regex.Matches(text, @"^[^\n;]*\blyr__\w*_(probe[A-Z][a-z]+)\([^\n;]*\{\n(.*?)^\}", RegexOptions.Multiline | RegexOptions.Singleline))
                bodies[m.Groups[1].Value] = Regex.Replace(m.Groups[2].Value, @"^#line.*\n", "", RegexOptions.Multiline);
        }
        Assert.Equal(["probeArena", "probeArray", "probeList"], bodies.Keys.Order(StringComparer.Ordinal));

        foreach (var (name, body) in bodies)
        {
            var start = body.IndexOf("bb0:", StringComparison.Ordinal);
            Assert.True(start >= 0, name);
            var code = body[start..];
            Assert.Contains("LYR_ATOMIC_LOAD(", code);
            var others = Regex.Matches(code, @"\b([A-Za-z_]\w*)\(")
                .Select(m => m.Groups[1].Value)
                .Where(called => !Regex.IsMatch(called,
                    "^(if|switch|sizeof|memcpy|INT64_C|UINT64_C|LYR_ATOMIC_LOAD|LYR_NO_STOP_BEGIN|LYR_NO_STOP_END|LYR_UNREACHABLE|LYR_UNLIKELY|LYR_LIKELY|LYR_CHECKED_\\w+|LYR_WRAP_\\w+|lyr__std_raw_(outOfRange|stale)\\w*)$"))
                .Distinct()
                .ToList();
            Assert.True(others.Count == 0, $"{name} ({profile}) may stop in: {string.Join(", ", others)}");
        }
    }

    // The same held on the IR, by the verifier: the marks stand in std.raw's get and set, and
    // anything that could stop put between them is a finding.
    [Fact]
    public void The_verifier_holds_the_stretch_between_the_marks()
    {
        var result = TestCompiler.Lower("app/main.lyr", """
            import std.raw { Arena, RawArray, RawList };
            struct P { x: int, y: int }
            fn main(): void {
                using let l = RawList<P>.new();
                l.push(P { x = 1, y = 2 });
                l[0] = l[0];
                using let r = RawArray<P>.new(2);
                r[0] = r[1];
                using let arena = Arena.new();
                let a = arena.array<P>(2);
                a[0] = a[1];
            }

            """);
        Assert.True(result.Ok && result.Ir is not null);
        var module = result.Ir!;
        Assert.Empty(IrVerifier.Verify(module));

        bool Marks(IrOp op) => op is CallImport call && module.Imports[call.Target.Value].Name == IrVerifier.NoStopBegin;
        var marked = module.Functions.SelectMany(f => f.Blocks).Where(b => b.Insts.Any(Marks)).ToList();
        Assert.True(marked.Count >= 6, $"only {marked.Count} stretches");

        var block = marked[0];
        var at = block.Insts.FindIndex(Marks);
        var mark = (CallImport)block.Insts[at];
        block.Insts.Insert(at + 1, mark);
        Assert.Contains(IrVerifier.Verify(module), f => f.Contains("inside one", StringComparison.Ordinal));
        block.Insts[at + 1] = new Call(null, new FunctionId(0), [], mark.Span);
        Assert.Contains(IrVerifier.Verify(module), f => f.Contains("may stop", StringComparison.Ordinal));
    }

    // What another thread may still be reading is not given back under it. One thread and an
    // address held in a local stand in for the reader that lost the race: the list moves on, blocks
    // of the old one's size are taken and written, and the address still reads the old value.
    [Theory]
    [InlineData("immix")]
    [InlineData("boehm")]
    public void A_block_let_go_of_stays_while_an_address_points_into_it(string gc)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.raw { RawArray, RawList };
            fn main(): void {
                let l = RawList<int>.new();
                for (_ in 0..8) {
                    l.push(7);
                }
                let old = l.asPtr();
                l.push(7);
                for (_ in 0..200) {
                    let filler = RawArray<int>.new(8);
                    filler.set(0, 99);
                    filler.close();
                }
                unsafe {
                    println(old[0]);
                }
                l.close();
            }

            """));
        Assert.Equal("7\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", gc));
    }
}

