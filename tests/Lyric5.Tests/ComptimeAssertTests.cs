using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>comptime assert</c>: a condition of the translation, asked for each instance.</summary>
[Collection("console")]
public class ComptimeAssertTests
{
    [Fact]
    public void A_condition_that_holds_says_nothing()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.meta { isStruct };

            const level = 3;
            comptime assert(level > 2, "too low");

            struct S {
                x: int,
                comptime assert(level == 3, "three");
            }

            struct Vec<T, const N: int> {
                lanes: T[N],
                comptime assert((N & (N - 1)) == 0, "a power of two");
                comptime assert(isStruct<T>() == false, "a scalar");
            }

            enum Flag<const N: int> {
                On;

                comptime assert(N > 0, "positive");
            }

            fn half<const N: int>(): int {
                comptime assert(N % 2 == 0, "even");
                return N / 2;
            }

            fn main(): void {
                comptime assert(level < 9, "small");
                let v = Vec<int, 2> { lanes = [1, 2] };
                let f: Flag<1> = .On;
                let _ = f;
                println(f"{v.lanes} {half<8>()}");
            }

            """));
        Assert.Equal("[1, 2] 4\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Theory]
    [InlineData("Vec<float32, 3>", 3)]
    [InlineData("Vec<int8, 128>", 128)]
    [InlineData("Mask<float, 6>", 6)]
    public void A_vector_of_a_lane_count_that_is_no_power_of_two_is_refused_where_the_type_is_asked_for(string type, int count)
    {
        var error = Refused($$"""
            import std.simd { Mask, Vec };

            fn take(v: ?{{type}}): void {
                let _ = v;
            }

            fn main(): void {
                take(null);
            }

            """);
        Assert.Contains($"error[LYR-CT0008]: the assertion does not hold: a vector holds a power of two of elements, from 1 to 64 (with ", error);
        Assert.Contains($"N = {count}", error);
        Assert.Contains("main.lyr:", error);
    }

    [Theory]
    [InlineData("let v = Vec.from([1, 2, 3]);\n    let _ = v.sum();")] // the count from the argument
    [InlineData("let _ = splat<3>().sum();")] // through a generic function
    public void A_lane_count_the_program_does_not_write_at_the_type_is_refused_too(string body)
    {
        var error = Refused($$"""
            import std.simd { Vec };

            fn splat<const N: int>(): Vec<int, N> {
                return Vec<int, N>.splat(1);
            }

            fn main(): void {
                {{body}}
            }

            """);
        Assert.Contains("error[LYR-CT0008]: the assertion does not hold: a vector holds a power of two of elements, from 1 to 64 (with ", error);
        Assert.Contains("N = 3", error);
    }

    [Fact]
    public void A_failing_condition_names_the_values_the_place_and_the_instances()
    {
        var error = Refused("""
            fn inner<const N: int>(a: int[N]): int {
                comptime assert(N % 2 == 0, "only an even length");
                return a[0];
            }

            fn outer<const M: int>(a: int[M]): int {
                return inner(a);
            }

            fn main(): void {
                let _ = outer([1, 2, 3]);
            }

            """);
        Assert.Contains("error[LYR-CT0008]: the assertion does not hold: only an even length (with N = 3)", error);
        Assert.Contains("main.lyr:11:", error);
        Assert.Contains("asked for through outer<3> → inner<3>", error);
    }

    [Theory]
    [InlineData("const level = 1;\ncomptime assert(level > 2, \"too low\");\n\nfn main(): void {}\n", "the assertion does not hold: too low")]
    [InlineData("struct Vec<const N: int> {\n    x: int,\n    comptime assert(N < 4, \"small\");\n}\n\nstruct Holder {\n    v: ?Vec<6>,\n}\n\nfn main(): void {\n    let _ = Holder { v = null };\n}\n", "small (with N = 6)")]
    [InlineData("struct Vec<const N: int> {\n    x: int,\n    comptime assert(N < 4, \"small\");\n}\n\nfn take(v: ?Vec<8>): void {\n    let _ = v;\n}\n\nfn main(): void {\n    take(null);\n}\n", "small (with N = 8)")]
    [InlineData("enum E<const N: int> {\n    A;\n\n    comptime assert(N > 0, \"positive\");\n}\n\nfn main(): void {\n    let _: E<0> = .A;\n}\n", "positive (with N = 0)")]
    [InlineData("import std.meta { isStruct };\n\nfn check<T>(): void {\n    comptime assert(isStruct<T>(), \"a struct\");\n}\n\nfn main(): void {\n    check<int>();\n}\n", "a struct (with T = int)")]
    [InlineData("fn f(n: int): void {\n    comptime assert(n > 0, \"n\");\n}\n\nfn main(): void {}\n", "LYR-SEM0100")]
    [InlineData("comptime assert(1, \"one\");\n\nfn main(): void {}\n", "LYR-SEM0001")]
    [InlineData("comptime assert(1 < 2);\n\nfn main(): void {}\n", "LYR-PAR0068")]
    [InlineData("const why = \"x\";\ncomptime assert(1 < 2, why);\n\nfn main(): void {}\n", "LYR-PAR0068")]
    public void A_condition_that_does_not_hold_stops_the_build(string program, string expected)
        => Assert.Contains(expected, Refused(program));

    [Fact]
    public void One_instance_asked_for_in_several_places_is_reported_once()
    {
        var error = Refused("""
            fn half<const N: int>(): int {
                comptime assert(N % 2 == 0, "even");
                return N / 2;
            }

            fn other(): int {
                return half<3>();
            }

            fn main(): void {
                let _ = half<3>() + half<3>() + other() + half<5>();
            }

            """);
        Assert.Equal(1, Count(error, "(with N = 3)"));
        Assert.Equal(1, Count(error, "(with N = 5)"));

        static int Count(string text, string part) => text.Split(part).Length - 1;
    }

    [Theory]
    [InlineData("fn f<const N: int>(): int {\n    comptime assert(10 / N > 1, \"small\");\n    return N;\n}\n\nfn main(): void {\n    let _ = f<0>();\n}\n", "divi")]
    [InlineData("fn bad(): bool {\n    panic(\"no answer\");\n}\n\ncomptime assert(bad(), \"asked\");\n\nfn main(): void {}\n", "no answer")]
    public void A_condition_that_fails_to_evaluate_is_reported(string program, string expected)
    {
        var error = Refused(program);
        Assert.Contains("LYR-CT0001", error);
        Assert.Contains(expected, error);
    }

    [Theory]
    [InlineData("const on = true;\n\nfn main(): void {\n    comptime if (on) {\n        let _ = 1;\n    } else {\n        comptime assert(false, \"not this one\");\n    }\n}\n")]
    [InlineData("const on = false;\n\nfn f<const N: int>(): void {\n    comptime if (on) {\n        comptime assert(N > 9, \"not this one\");\n    }\n}\n\nfn main(): void {\n    f<1>();\n}\n")]
    [InlineData("import std.meta { isStruct };\n\nstruct S { x: int, }\n\nfn f<T>(): void {\n    comptime if (isStruct<T>()) {\n        comptime assert(true, \"a struct\");\n    } else {\n        let _ = 1;\n    }\n}\n\nfn g<T>(): void {\n    comptime if (isStruct<T>()) {\n        comptime assert(false, \"not this one\");\n    }\n}\n\nfn main(): void {\n    f<int>();\n    g<int>();\n}\n")]
    [InlineData("import std.meta { isStruct };\n\nfn main(): void {\n    comptime if (isStruct<int>()) {\n        comptime assert(false, \"not this one\");\n    }\n}\n")]
    public void A_condition_in_a_branch_that_is_not_chosen_says_nothing(string program)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", program));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 0, error);
    }

    [Theory]
    [InlineData("const on = false;\n\nfn main(): void {\n    comptime if (on) {\n        let _ = 1;\n    } else {\n        comptime assert(false, \"this one\");\n    }\n}\n")]
    [InlineData("const on = true;\n\nfn f<const N: int>(): void {\n    comptime if (on) {\n        comptime assert(N > 9, \"this one\");\n    }\n}\n\nfn main(): void {\n    f<1>();\n}\n")]
    [InlineData("import std.meta { isStruct };\n\nfn g<T>(): void {\n    comptime if (isStruct<T>()) {\n        let _ = 1;\n    } else {\n        comptime assert(false, \"this one\");\n    }\n}\n\nfn main(): void {\n    g<int>();\n}\n")]
    public void A_condition_in_the_chosen_branch_is_asked(string program)
        => Assert.Contains("the assertion does not hold: this one", Refused(program));

    [Fact]
    public void An_import_used_by_a_condition_alone_is_used()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/sizes.lyr", "pub const width = 8;\n"),
            ("src/main.lyr", "import app.sizes { width };\n\ncomptime assert(width > 4, \"wide\");\n\nfn main(): void {}\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("warning", error);
    }

    [Fact]
    public void An_instance_nobody_asks_for_is_not_checked()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr",
            "fn unused<const N: int>(): void {\n    comptime assert(N > 0, \"positive\");\n}\n\nfn main(): void {}\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 0, error);
    }

    private static string Refused(string program)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", program));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 1, $"exit {exit}\n{error}");
        Assert.DoesNotContain("LYR-ICE", error);
        return error;
    }
}
