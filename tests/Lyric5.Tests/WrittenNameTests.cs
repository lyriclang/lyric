using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What the compiler writes into a module — the derived <c>Debug</c>, the <c>equals</c> and
/// <c>hash</c> of an <c>Identity</c> — means <c>std.core</c>'s names, whatever the module or an
/// import calls so. The names the program wrote there, its types and fields, stay its own.
/// </summary>
[Collection("console")]
public class WrittenNameTests
{
    private const string Shown = """
        class Parts {
            var a: int[] = [1],
            var o: ?int = 2,
            var v: Slice<int>,
        }

        enum Choice {
            Many(int[]),
        }

        fn main(): void {
            let xs = [3];
            println(Parts { v = xs[0..1] }.debug());
            println(Choice.Many([4]).debug());
        }
        """;

    private const string Compared = """
        class Node :: [Identity] {
            var n: int = 1,
        }

        fn main(): void {
            let a = Node { };
            let held = Map<Node, int>.new();
            held.insert(a, 1);
            println(f"{a == a} {a == Node { }} {held.containsKey(a)}");
        }
        """;

    private const string Imports = "import std.io { println };\nimport std.collections { Map };\n";

    private static void Prints(string expected, string program, string declared, string? names = null)
    {
        var main = Imports + (names is null ? "" : $"import self.names {{ {names} }};\n") + "\n" + declared + "\n\n" + program + "\n";
        List<(string, string)> files = [("lyric.toml", AppManifest), ("src/main.lyr", main)];
        if (names is not null)
            files.Add(("src/names.lyr", string.Concat(names.Split(", ").Select(n => $"pub let {n} = 5;\n"))));
        var root = Package([.. files]);
        Assert.Equal(expected, BuildAndRun(root, "app", "build", "-C", root));
    }

    [Theory]
    [InlineData("fn debugArray<T :: [Debug]>(xs: T[]): string { return \"mine\"; }")]
    [InlineData("fn debugOptional<T :: [Debug]>(o: ?T): string { return \"mine\"; }")]
    [InlineData("fn debugSlice<T :: [Debug]>(xs: Slice<T>): string { return \"mine\"; }")]
    [InlineData("class StringBuilder {\n    static fn new(): StringBuilder { return StringBuilder { }; }\n"
        + "    fn appendStr(s: string): void {}\n    fn toString(): string { return \"mine\"; }\n}")]
    [InlineData("class StringBuilder { }")]
    [InlineData("let debugArray = 1;\nlet debugOptional = 2;\nlet debugSlice = 3;\nlet StringBuilder = 4;")]
    [InlineData("class Debug { }")]
    public void The_derived_debug_renders_through_the_core(string declared) =>
        Prints("Parts { a = [1], o = 2, v = [3] }\nChoice.Many([4])\n", Shown, declared);

    [Fact]
    public void The_derived_debug_takes_no_imported_name() =>
        Prints("Parts { a = [1], o = 2, v = [3] }\nChoice.Many([4])\n", Shown, "",
            "debugArray, debugOptional, debugSlice, StringBuilder");

    [Theory]
    [InlineData("fn same<T>(a: T, b: T): bool { return false; }")]
    [InlineData("fn hashIdentityInto<T, H>(o: T, &h: H): void { println(\"mine\"); }")]
    [InlineData("let same = 1;\nlet hashIdentityInto = 2;")]
    [InlineData("class Hasher { }")]
    [InlineData("class Equatable { }\nclass Hashable { }")]
    public void The_identity_members_are_the_cores(string declared) =>
        Prints("true false true\n", Compared, declared);

    /// <summary>A field of the name is read through <c>this</c> and stands in nothing's way.</summary>
    [Fact]
    public void A_field_of_a_helpers_name_renders_as_a_field() =>
        Prints("Parts { debugArray = [1], StringBuilder = 2, same = true }\n", """
            class Parts {
                var debugArray: int[] = [1],
                var StringBuilder: int = 2,
                var same: bool = true,
            }

            fn main(): void {
                println(Parts { }.debug());
            }
            """, "");

    /// <summary>A type the program wrote into a block stays the program's: the field types of a
    /// synthesized <c>default()</c>, named as the compiler names its helpers.</summary>
    [Fact]
    public void A_default_builds_the_programs_own_types() =>
        Prints("Holder { built = StringBuilder { n = 7 } }\n", """
            class StringBuilder :: [Default] {
                var n: int = 7,
            }

            class Holder :: [Default] {
                var built: StringBuilder,
            }

            fn main(): void {
                println(Holder.default().debug());
            }
            """, "");

    /// <summary>A missing member of an optional is said once, the call of it included.</summary>
    [Theory]
    [InlineData("let shown = seed?.debug();")]
    [InlineData("let shown = seed?.nope(1);")]
    [InlineData("let shown = seed?.nope;")]
    public void A_missing_member_behind_a_question_mark_is_refused_once(string use)
    {
        var main = "class Work {\n    var job: fn() -> void = () => { },\n}\n\nfn main(): void {\n"
            + $"    let seed: ?Work = null;\n    {use}\n    let _ = shown;\n}}\n";
        var (exit, output, error) = Run("build", "-C", Package(("lyric.toml", AppManifest), ("src/main.lyr", main)));
        Assert.True(exit == 1, output + error);
        Assert.Equal(1, error.Split("error[").Length - 1);
        Assert.Contains("error[LYR-SEM0012]", error);
    }
}
