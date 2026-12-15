using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyric fix</c> (spec 16 §6): the safe changes of the findings in the package's own files, pass
/// after pass until none is left; what needs a reader stays, and a second run changes nothing.
/// </summary>
[Collection("console")]
public class FixTests
{
    private const string Manifest = AppManifest + "\n[lints]\nwarn = [\"needless-return\"]\n";

    private const string Before = """
        import std.io { println, print };

        @Deprecated { message = "renamed", replacement = "twice" }
        fn double(x: int): int {
            return x * 2;
        }

        fn twice(x: int): int {
            return x * 2;
        }

        fn pure(): int {
            return 1;
        }

        fn main(): void {
            var total = double(2);
            var count = 0;
            count = count++;
            let my_val = try pure();
            println(f"{total} {count} {my_val}");
            return;
        }

        """;

    // six kinds made: the name out of the import, 'let', the replacement, 'x++', the 'try', the
    // 'return' — and the new name of 'my_val', which needs a reader, left as it is
    private const string After = """
        import std.io { println };

        @Deprecated { message = "renamed", replacement = "twice" }
        fn double(x: int): int {
            return x * 2;
        }

        fn twice(x: int): int {
            return x * 2;
        }

        fn pure(): int {
            return 1;
        }

        fn main(): void {
            let total = twice(2);
            var count = 0;
            count++;
            let my_val = pure();
            println(f"{total} {count} {my_val}");
        }

        """;

    private const string Loud =
        "pub extend string {\n    pub fn shout(): string {\n        return this + \"!\";\n    }\n}\n\npub fn tag(): int {\n    return 1;\n}\n";

    private const string Near = "import app.loud { tag };\n\npub fn t(): int {\n    return tag();\n}\n";

    [Fact]
    public void A_member_a_block_adds_in_a_module_not_imported_gets_the_import_written()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/loud.lyr", Loud), ("src/near.lyr", Near),
            ("src/main.lyr", "import app.near { t };\n\nfn main(): int {\n    let _ = \"hey\".shout();\n    return t();\n}\n"));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal("import app.near { t };\nimport app.loud;\n\nfn main(): int {\n    let _ = \"hey\".shout();\n    return t();\n}\n",
            File.ReadAllText(Path.Combine(root, "src", "main.lyr")).Replace("\r\n", "\n"));
        var (again, _, said) = RunRaw("check", "-C", root, "--color", "never");
        Assert.True(again == 0, said);
    }

    [Fact]
    public void A_repair_that_needs_a_reader_is_left_alone_by_fix()
    {
        const string program = "fn main(): void {\n    let n = 1;\n    n = 2;\n    let _ = n;\n}\n";
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", program));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.NotEqual(0, exit);
        Assert.Equal(program, File.ReadAllText(Path.Combine(root, "src", "main.lyr")).Replace("\r\n", "\n"));
        Assert.Contains("LYR-SEM0019", error);
    }

    [Fact]
    public void The_safe_changes_are_made_and_what_needs_a_reader_stays()
    {
        var root = Package(("lyric.toml", Manifest), ("src/main.lyr", Before));
        var main = Path.Combine(root, "src", "main.lyr");
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal(After, File.ReadAllText(main));
        Assert.Contains("Fixed src/main.lyr (6 changes)", error);
        Assert.Contains("warning[LYR-SEM0215]: 'my_val' is a local", error);

        var (again, _, said) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.Equal(0, again);
        Assert.Equal(After, File.ReadAllText(main));
        Assert.DoesNotContain("Fixed", said);
        Assert.Equal(0, RunRaw("build", "-C", root, "--color", "never").Exit);
    }

    [Fact]
    public void A_dry_run_prints_the_diff_and_writes_nothing()
    {
        var root = Package(("lyric.toml", Manifest), ("src/main.lyr", Before));
        var (exit, output, _) = RunRaw("fix", "-C", root, "--dry-run", "--color", "never");
        Assert.Equal(0, exit);
        Assert.Equal(Before, File.ReadAllText(Path.Combine(root, "src", "main.lyr")));
        Assert.StartsWith("--- a/src/main.lyr\n+++ b/src/main.lyr\n@@ -1,4 +1,4 @@\n-import std.io { println, print };\n+import std.io { println };\n", output);
        Assert.Contains("-    var total = double(2);\n+    let total = twice(2);\n", output);
        Assert.Contains("-    return;\n }\n", output);
    }

    [Fact]
    public void The_json_form_says_each_change()
    {
        var root = Package(("lyric.toml", Manifest), ("src/main.lyr", Before));
        var (exit, output, _) = RunRaw("fix", "-C", root, "--json");
        Assert.Equal(0, exit);
        var changes = output.Split('\n').Where(l => l.StartsWith("{\"type\":\"fix\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(6, changes.Count);
        Assert.Contains(changes, c => c.Contains("\"code\":\"LYR-SEM0075\"") && c.Contains("\"text\":\"let\"") && c.Contains("\"line\":17"));
    }

    /// <summary>Names out of one list — the last two, whose changes overlap, in two passes —; the
    /// import out of the file where none of its names is used.</summary>
    [Fact]
    public void An_import_loses_its_unused_names_and_goes_where_none_is_used()
    {
        const string main = """
            import std.collections { List, Map, Set };
            import std.math { abs, max };

            fn main(): void {
                let xs = List<int>.new();
                let _ = xs;
            }

            """;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal("""
            import std.collections { List };

            fn main(): void {
                let xs = List<int>.new();
                let _ = xs;
            }

            """, File.ReadAllText(Path.Combine(root, "src", "main.lyr")));
    }

    /// <summary>A dependency's findings are said with <c>--warn-deps</c> and never changed.</summary>
    [Fact]
    public void A_dependencys_files_are_not_changed()
    {
        const string lib = "pub fn helper(): int {\n    var n = 2;\n    return n;\n}\n";
        var root = Package(
            ("dep/lyric.toml", "[package]\nname = \"dep\"\nversion = \"0.1.0\"\n"),
            ("dep/src/lib.lyr", lib),
            ("app/lyric.toml", AppManifest + "\n[dependencies]\ndep = { path = \"../dep\" }\n"),
            ("app/src/main.lyr", "import dep { helper };\n\nfn main(): void {\n    var x = helper();\n    let _ = x;\n}\n"));
        var (exit, _, error) = RunRaw("fix", "-C", Path.Combine(root, "app"), "--warn-deps", "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal(lib, File.ReadAllText(Path.Combine(root, "dep", "src", "lib.lyr")));
        Assert.Contains("let x = helper();", File.ReadAllText(Path.Combine(root, "app", "src", "main.lyr")));
        Assert.Contains("warning[LYR-SEM0075]: 'n' is never reassigned", error);
    }

    /// <summary>An import whose names go unused while the file calls what its module's blocks add:
    /// the module stays, alone — taken out, the call would be refused.</summary>
    [Fact]
    public void An_import_whose_module_adds_what_the_file_calls_keeps_the_module()
    {
        const string main = """
            import std.encoding { Hex };

            fn main(): void {
                let x: uint16 = 513;
                let _ = x.toBytesBE();
            }

            """;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal("""
            import std.encoding;

            fn main(): void {
                let x: uint16 = 513;
                let _ = x.toBytesBE();
            }

            """, File.ReadAllText(Path.Combine(root, "src", "main.lyr")));
        var (built, _, said) = RunRaw("check", "-C", root, "--color", "never");
        Assert.True(built == 0, said);
    }

    /// <summary>A call that writes fewer type arguments than the function has: each one left out
    /// becomes a '_', the call the inference would have made — 'arrayOf' has 'T' and 'E', what its
    /// function throws.</summary>
    [Fact]
    public void A_call_with_too_few_type_arguments_gets_a_placeholder_for_each()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { arrayOf };

            fn main(): int {
                let rows = arrayOf<string[]>(2, (_) => arrayOf<string>(3, (_) => "x"));
                return rows.length() + rows[0].length();
            }

            """));
        var (before, _, said) = RunRaw("check", "-C", root, "--color", "never");
        Assert.Equal(1, before);
        Assert.Contains("generic function 'arrayOf' expects 2 type argument(s), got 1", said);
        Assert.Contains("its type parameters are T, E; '_' leaves one to the inference", said);

        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Contains("let rows = arrayOf<string[], _>(2, (_) => arrayOf<string, _>(3, (_) => \"x\"));",
            File.ReadAllText(Path.Combine(root, "src", "main.lyr")));
        Assert.Equal(0, RunRaw("check", "-C", root).Exit);
    }

    [Fact]
    public void Colon_and_missing_equals_fixes_keep_clean_spacing_and_naming_skips_self_replacement()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { OnType };

            struct Tag :: [OnType] {
                order: int = 0,
            }

            @Tag { order: 1 }
            struct Point {
                x: int,
                y: int,
            }

            fn main(): void {
                let a = Point { x: 1, y : 2 };
                let b = Point { x:3, y 4 };
                let _1 = a.x + a.y + b.x + b.y;
                let _ = _1;
            }

            """));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        var fixedSrc = File.ReadAllText(Path.Combine(root, "src", "main.lyr"));
        Assert.Contains("@Tag { order = 1 }", fixedSrc);
        Assert.Contains("let a = Point { x = 1, y = 2 };", fixedSrc);
        Assert.Contains("let b = Point { x = 3, y = 4 };", fixedSrc);
        Assert.DoesNotContain("= help: '_1'", error);
        Assert.Equal(0, RunRaw("check", "-C", root).Exit);
    }
}
