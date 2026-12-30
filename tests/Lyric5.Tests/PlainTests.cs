using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>Plain</c>, the trait of a type that refers to nothing the collector manages: who has it,
/// where a type that does not is refused, and what a bound of it allows.
/// </summary>
[Collection("console")]
public class PlainTests
{
    private const string Main = "\n\nfn main(): void {\n}\n";

    private static (int Exit, string Error) Build(string source)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source + Main));
        var (exit, _, error) = Run("build", "-C", dir, "--emit", "ir");
        return (exit, error);
    }

    /// <summary>Every kind of reference the collector manages, alone and deep inside another
    /// type: the declaration is refused and the field is named.</summary>
    [Theory]
    [InlineData("struct S :: [Plain] { a: string }", "its 'a' is a 'string'")]
    [InlineData("struct S :: [Plain] { a: int[] }", "its 'a' is a 'int[]'")]
    [InlineData("struct S :: [Plain] { a: Slice<int> }", "its 'a' is a 'Slice<int>'")]
    [InlineData("struct S :: [Plain] { a: List<int> }", "its 'a' is a 'List<int>'")]
    [InlineData("class C {}\nstruct S :: [Plain] { a: C }", "its 'a' is a 'C'")]
    [InlineData("struct S :: [Plain] { a: fn(int) -> int }", "its 'a' is a 'fn(int) -> int'")]
    [InlineData("interface I {}\nstruct S :: [Plain] { a: I }", "its 'a' is a 'I'")]
    [InlineData("struct S :: [Plain] { a: Coroutine<int> }", "its 'a' is a 'Coroutine<int>'")]
    [InlineData("struct S :: [Plain] { a: ?string }", "its 'a' is a 'string'")]
    [InlineData("struct S :: [Plain] { a: (int, string) }", "its 'a.1' is a 'string'")]
    [InlineData("struct S :: [Plain] { a: string[4] }", "its 'a' is a 'string'")]
    [InlineData("struct T { b: string }\nstruct S :: [Plain] { a: T }", "its 'a.b' is a 'string'")]
    [InlineData("struct T { b: int }\nstruct S :: [Plain] { a: T }", "its 'a' is a 'T', which does not declare ':: [Plain]'")]
    [InlineData("struct T { b: int }\nstruct S :: [Plain] { a: ?(T, int) }", "which does not declare ':: [Plain]'")]
    [InlineData("enum E :: [Plain] { None, Some(int[]) }", "its 'Some.0' is a 'int[]'")]
    [InlineData("enum E :: [Plain] { None, Some { name: string } }", "its 'Some.name' is a 'string'")]
    [InlineData("struct S<T> :: [Plain] { a: T }", "its 'a' is a 'T', which no bound holds to 'Plain'")]
    [InlineData("struct P<T> { a: T }\nextend<T> P<T> :: [Plain] {}", "which no bound holds to 'Plain'")]
    [InlineData("class C :: [Plain] {}", "it is a class")]
    [InlineData("struct S { a: string }\nextend S :: [Plain] {}", "its 'a' is a 'string'")]
    [InlineData("extend string :: [Plain] {}", "a 'string' is no value")]
    [InlineData("interface Shape :: [Plain] {}\nclass C :: [Shape] {}", "it is a class")]
    [InlineData("import std.ffi { GcHandle };\nclass C {}\nstruct S :: [Plain] { a: GcHandle<C> }", "keep its 'asPtr()' instead")]
    public void A_declaration_that_holds_a_reference_is_refused(string declarations, string why)
    {
        var (exit, error) = Build(declarations);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-SEM0248]", error);
        Assert.Contains(why, error);
    }

    [Theory]
    [InlineData("extend<T> T[] :: [Plain] {}")]
    [InlineData("extend<T> T :: [Plain] {}")]
    [InlineData("extend<T> ?T :: [Plain] {}")]
    public void No_block_gives_it_to_a_shape_or_to_every_type(string declarations)
    {
        var (exit, error) = Build(declarations);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-SEM0248]: no block gives 'Plain'", error);
    }

    /// <summary>What has it without saying so, and what declares it.</summary>
    [Theory]
    [InlineData("int")]
    [InlineData("uint8")]
    [InlineData("float32")]
    [InlineData("bool")]
    [InlineData("char")]
    [InlineData("*int")]
    [InlineData("*mut string")]
    [InlineData("?*int")]
    [InlineData("Ptr<int>")]
    [InlineData("CStr")]
    [InlineData("extern \"C\" fn(int) -> int")]
    [InlineData("int[4]")]
    [InlineData("(int, float)")]
    [InlineData("?int")]
    [InlineData("U")]
    [InlineData("B")]
    [InlineData("S")]
    [InlineData("?(S, E)")]
    [InlineData("Vec<float32, 4>")]
    [InlineData("Mask<float32, 4>")]
    [InlineData("P<int>")]
    [InlineData("Other")]
    public void A_type_that_refers_to_nothing_managed_meets_the_bound(string type)
    {
        var (exit, error) = Build($$"""
            import std.ffi { CStr, Ptr };
            import std.simd { Mask, Vec };
            union U { a: int, b: float }
            bits B: uint8 { a: uint8 at 0..=2 }
            struct S :: [Plain] { a: int, b: ?*string }
            enum E :: [Plain] { None, Some(S), Named { p: *int } }
            struct P<T> { a: T }
            extend<T :: [Plain]> P<T> :: [Plain] {}
            struct Other { x: int }
            extend Other :: [Plain] {}

            fn plain<T :: [Plain]>(): void {}

            fn use(): void { plain<{{type}}>(); }
            """);
        Assert.True(exit == 0, error);
    }

    /// <summary>The value types of std that hold nothing managed declare it, so no package has
    /// to: two packages that each gave it to one type would not build together.</summary>
    [Fact]
    public void The_plain_types_of_std_declare_it()
    {
        string[] types =
        [
            "Duration", "Instant", "Monotonic", "Date", "Time", "Weekday", "TimeErrorKind", "IpAddr", "SocketAddr",
            "Shutdown", "HttpErrorKind", "StdStream", "Color", "Style", "KeyCode", "KeyMods", "KeyEvent",
            "MouseKind", "MouseEvent", "IoErrorKind", "SeekFrom", "Case", "DecodeErrorKind", "Signal", "Stdio",
            "ExitStatus", "Component", "Ordering", "RangeFull", "Range<int>", "RangeInclusive<char>",
            "RangeFrom<int>", "RangeTo<int>",
        ];
        var (exit, error) = Build("""
            import std.codec { Case, DecodeErrorKind };
            import std.http { HttpErrorKind };
            import std.io { IoErrorKind, SeekFrom };
            import std.net { IpAddr, Shutdown, SocketAddr };
            import std.os { Signal };
            import std.process { ExitStatus, Stdio };
            import std.term { Color, KeyCode, KeyEvent, KeyMods, MouseEvent, MouseKind, StdStream, Style };
            import std.time { Date, Duration, Instant, Monotonic, Time, TimeErrorKind, Weekday };
            import std.uri { Component };

            fn plain<T :: [Plain]>(): void {}

            fn use(): void {

            """ + string.Concat(types.Select(t => $"    plain<{t}>();\n")) + "}");
        Assert.True(exit == 0, error);
    }

    [Theory]
    [InlineData("string")]
    [InlineData("int[]")]
    [InlineData("Slice<int>")]
    [InlineData("C")]
    [InlineData("I")]
    [InlineData("Plain")]
    [InlineData("fn() -> void")]
    [InlineData("T")]
    [InlineData("(int, T)")]
    [InlineData("P<string>")]
    public void A_type_that_does_not_is_refused_at_the_bound(string type)
    {
        var (exit, error) = Build($$"""
            class C {}
            interface I {}
            struct T { x: int }
            struct P<V> { a: V }
            extend<V :: [Plain]> P<V> :: [Plain] {}

            fn plain<X :: [Plain]>(): void {}

            fn use(): void { plain<{{type}}>(); }
            """);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-SEM0028]", error);
        Assert.Contains("on 'X'", error);
    }

    /// <summary>A generic body is checked once: under the bound its access through a pointer is
    /// allowed, and each call is held to the bound.</summary>
    [Fact]
    public void A_bound_lets_a_generic_body_read_and_write_through_a_pointer()
    {
        var (exit, error) = Build("""
            import std.ffi { Ptr };

            struct S :: [Plain] { var a: int }

            fn put<T :: [Plain]>(p: *mut T, q: Ptr<T>, v: T): void {
                unsafe {
                    p[0] = v;
                    q.write(p.read());
                }
            }

            fn use(p: *mut S, q: Ptr<S>): void { put(p, q, S { a = 1 }); }
            """);
        Assert.True(exit == 0, error);
    }

    /// <summary>A field that a package adds to a type it declared <c>Plain</c> is reported in the
    /// package, not where the type is used.</summary>
    [Fact]
    public void A_reference_added_to_a_type_of_a_package_is_reported_at_its_declaration()
    {
        var root = Package(
            ("app/lyric.toml", AppManifest + "\n[dependencies]\ngeo = { path = \"../geo\" }\n"),
            ("app/src/main.lyr", "import geo { Point };\n\nfn plain<T :: [Plain]>(): void {}\n\nfn main(): void { plain<Point>(); }\n"),
            ("geo/lyric.toml", "[package]\nname = \"geo\"\nversion = \"1.0.0\"\n"),
            ("geo/src/lib.lyr", "pub struct Point :: [Plain] { pub x: int, pub label: string }\n"));
        var (exit, _, error) = Run("build", "-C", Path.Combine(root, "app"), "--emit", "ir");
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-SEM0248]: 'Point' is not 'Plain': its 'label' is a 'string'", error);
        Assert.Contains("lib.lyr", error);
        Assert.DoesNotContain("LYR-SEM0028", error);
    }

    /// <summary>A generic type of a package is given the trait under a bound, and another
    /// package's type by the program.</summary>
    [Fact]
    public void A_block_gives_it_across_packages()
    {
        var root = Package(
            ("app/lyric.toml", AppManifest + "\n[dependencies]\ngeo = { path = \"../geo\" }\n"),
            ("app/src/main.lyr", """
                import geo { Pair, Raw };

                extend<T :: [Plain]> Pair<T> :: [Plain] {}
                extend Raw :: [Plain] {}

                fn plain<T :: [Plain]>(): void {}

                fn main(): void {
                    plain<Pair<int>>();
                    plain<Raw>();
                    plain<Pair<string>>();
                }
                """),
            ("geo/lyric.toml", "[package]\nname = \"geo\"\nversion = \"1.0.0\"\n"),
            ("geo/src/lib.lyr", "pub struct Pair<T> { a: T, b: T }\npub struct Raw { x: int }\n"));
        var (exit, _, error) = Run("build", "-C", Path.Combine(root, "app"), "--emit", "ir");
        Assert.Equal(1, exit);
        Assert.Contains("'Pair<string>' does not satisfy constraint 'Plain'", error);
        Assert.Equal(1, error.Split("error[").Length - 1);
    }

    /// <summary>A program's own type of the name, or one it imports, comes first, and its code
    /// builds as before.</summary>
    [Theory]
    [InlineData("struct Plain { x: int }\nfn f(p: Plain): int { return p.x; }")]
    [InlineData("interface Plain { fn name(): string; }\nstruct S :: [Plain] { s: string,\n    fn name(): string { return this.s; } }")]
    public void An_own_type_of_the_name_comes_first(string declarations)
    {
        var (exit, error) = Build(declarations);
        Assert.True(exit == 0, error);
    }
}
