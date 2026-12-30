using Lyric.Compiler;
using Lyric.Core;
using Lyric5.Build;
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

    /// <summary>The tests are the package's own files: 'fix' changes them as it changes src/.</summary>
    [Fact]
    public void Fix_changes_the_tests_too()
    {
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", "pub fn two(): int {\n    return 2;\n}\n\nfn main(): void {}\n"),
            ("tests/two.lyr", "import app.main { two };\n\n@Test\nfn twice(): void {\n    var n = two();\n    let _ = n;\n}\n"));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Contains("let n = two();", File.ReadAllText(Path.Combine(root, "tests", "two.lyr")));
    }

    /// <summary>A package with programs and a library: what 'check' reads of it — every module
    /// under src/, the library's beside the programs' —, 'fix' reads too.</summary>
    [Fact]
    public void Fix_changes_what_check_reports_in_a_library_beside_the_programs()
    {
        const string extra = "pub fn onlyTheLibrary(): int {\n    var n = 2;\n    return n;\n}\n";
        var root = Package(("lyric.toml", AppManifest + "\n[[bin]]\nname = \"one\"\nentry = \"src/one.lyr\"\n"),
            ("src/one.lyr", "fn main(): void {}\n"), ("src/lib.lyr", "pub import app.extra { onlyTheLibrary };\n"),
            ("src/extra.lyr", extra));
        var (_, _, said) = RunRaw("check", "-C", root, "--color", "never");
        Assert.Contains("warning[LYR-SEM0075]", said);

        var (dry, diff, _) = RunRaw("fix", "-C", root, "--dry-run", "--color", "never");
        Assert.Equal(0, dry);
        Assert.Contains("+    let n = 2;\n", diff);

        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal(extra.Replace("var n", "let n"), File.ReadAllText(Path.Combine(root, "src", "extra.lyr")));
        var (_, _, after) = RunRaw("check", "-C", root, "--color", "never");
        Assert.DoesNotContain("warning", after);
    }

    /// <summary>Several compilations, one count: what is over the limit is said once, a finding two
    /// programs share counted once.</summary>
    [Fact]
    public void Several_programs_say_one_count_of_what_is_not_shown()
    {
        static string Wrong(string prefix, int count) =>
            string.Concat(Enumerable.Range(0, count).Select(i => $"pub fn {prefix}{i}(): int {{\n    return true;\n}}\n\n"));
        var root = Package(("lyric.toml", AppManifest + "\n[[bin]]\nname = \"one\"\nentry = \"src/one.lyr\"\n\n[[bin]]\nname = \"two\"\nentry = \"src/two.lyr\"\n"),
            ("src/shared.lyr", Wrong("s", 3)),
            ("src/one.lyr", "import app.shared { s0 };\n\nfn main(): void {\n    let _ = s0();\n}\n\n" + Wrong("a", 2)),
            ("src/two.lyr", "import app.shared { s0 };\n\nfn main(): void {\n    let _ = s0();\n}\n\n" + Wrong("b", 4)));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--max-errors", "2", "--color", "never");
        Assert.Equal(1, exit);
        Assert.Equal(2, Occurrences(error, "error[LYR-"));
        Assert.Equal(1, Occurrences(error, "not shown"));
        Assert.Contains("note: 7 more errors not shown; '--max-errors 0' shows all", error);
        Assert.Contains("--max-errors <n>", RunRaw("help", "fix").Out);
    }

    /// <summary>Three programs and a module they share, each file with an import it does not use.</summary>
    private static string ThreePrograms(string twice = "")
    {
        var use = "import app.shared { two };\nimport app.extra { extra };\n\nfn main(): void {\n    let _ = two();\n}\n";
        return Package(("lyric.toml", TwoBins + "\n[[bin]]\nname = \"three\"\nentry = \"src/three.lyr\"\n"),
            ("src/extra.lyr", "pub fn extra(): int {\n    return 0;\n}\n"),
            ("src/shared.lyr", "import app.extra { extra };\n\npub fn two(): int {\n    return 2;\n}\n"),
            ("src/one.lyr", use + twice), ("src/two.lyr", use), ("src/three.lyr", use));
    }

    /// <summary>A pass reads the programs in one compilation, as <c>check</c> does, not one by
    /// one.</summary>
    [Fact]
    public void A_pass_reads_the_programs_of_a_package_once()
    {
        var root = ThreePrograms();
        var programs = Lyric5.Build.Project.ProgramsOf(root, offline: true, locked: false)!.ToList();
        int joint = 0, apart = 0;
        var checks = Lyric5.Build.Pipeline.ChecksOf(programs)
            .Select(Func<Lyric.Compiler.CompileResult> (check) => () => { apart++; return check(); }).ToList();
        var exit = Lyric5.Build.FixRun.Run(checks, path => path.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase),
            root, dryRun: false, TextWriter.Null, TextWriter.Null,
            () => { joint++; return Lyric5.Build.Pipeline.ReadTogether(programs); });
        Assert.Equal(0, exit);
        // one pass that changes, one that finds nothing
        Assert.Equal((2, 0), (joint, apart));
        foreach (var file in new[] { "shared", "one", "two", "three" })
            Assert.Equal(file == "shared" ? 0 : 1, Occurrences(File.ReadAllText(Path.Combine(root, "src", file + ".lyr")), "import "));
    }

    /// <summary>An error of one program keeps one compilation from linting any: what the others'
    /// lints would change is changed all the same.</summary>
    [Fact]
    public void A_lint_of_one_program_is_fixed_beside_an_error_of_another()
    {
        var root = ThreePrograms("\npub fn wrong(): int {\n    return true;\n}\n");
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 1, error);
        Assert.DoesNotContain("import app.extra", File.ReadAllText(Path.Combine(root, "src", "two.lyr")));
        Assert.DoesNotContain("import app.extra", File.ReadAllText(Path.Combine(root, "src", "three.lyr")));
    }

    /// <summary>Which module an offered import names comes from what is loaded: it is asked of each
    /// program.</summary>
    [Fact]
    public void An_offered_import_is_read_program_by_program()
    {
        var uses = "import app.shared { go };\n\nfn main(): void {\n    let _ = go();\n}\n";
        var root = Package(("lyric.toml", TwoBins),
            ("src/thing.lyr", "pub struct Thing {}\n"),
            ("src/more.lyr", "import app.thing { Thing };\n\nextend Thing {\n    pub fn size(): int {\n        return 1;\n    }\n}\n"),
            ("src/shared.lyr", "import app.thing { Thing };\n\npub fn go(): int {\n    return Thing {}.size();\n}\n"),
            ("src/one.lyr", "import app.more;\n" + uses), ("src/two.lyr", uses));
        var programs = Lyric5.Build.Project.ProgramsOf(root, offline: true, locked: false)!.ToList();
        Assert.Null(Lyric5.Build.Pipeline.ReadTogether(programs));
        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal(1, Occurrences(File.ReadAllText(Path.Combine(root, "src", "shared.lyr")), "import app.more;"));
    }

    /// <summary>A module a build script writes is there for <c>fix</c> as for <c>check</c>: the
    /// script runs once, before the first pass, and what it wrote is not changed.</summary>
    [Theory]
    [InlineData("src/main.lyr", "")]
    [InlineData("src/lib.lyr", "")]
    [InlineData("src/main.lyr", "src/main.lyr")]
    public void The_build_script_runs_once_before_the_passes(string entry, string named)
    {
        const string script = "import std.build;\nimport std.fs;\nimport std.path;\n\nfn main(): void throws Error {\n"
            + "    build.warn(\"the script ran\");\n"
            + "    try fs.writeText(path.join(build.genDir(), \"answer.lyr\"),\n"
            + "        \"import std.collections { List };\\n\\npub fn answer(): int { return 42; }\\n\");\n}\n";
        var body = entry == "src/main.lyr" ? "fn main(): void {\n    let _ = answer();\n}\n" : "pub fn asked(): int {\n    return answer();\n}\n";
        var root = Package(("lyric.toml", AppManifest), ("build.lyr", script),
            (entry, "import app.gen.answer { answer };\nimport std.collections { List };\n\n" + body));
        var (exit, _, error) = RunRaw([.. new[] { "fix", "-C", root, "--color", "never" },
            .. named.Length == 0 ? Array.Empty<string>() : [Path.Combine(root, named)]]);
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("std.collections", File.ReadAllText(Path.Combine(root, entry)));
        Assert.Contains("std.collections", File.ReadAllText(Path.Combine(root, "gen", "answer.lyr")));
        Assert.Equal(1, Occurrences(error, "the script ran"));
    }

    /// <summary>A script that fails stops <c>fix</c> before it reads anything, and says what it
    /// wrote.</summary>
    [Theory]
    [InlineData("--dry-run")]
    [InlineData(null)]
    public void A_build_script_that_fails_stops_fix(string? option)
    {
        var source = "import std.collections { List };\n\nfn main(): void {}\n";
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", source),
            ("build.lyr", "fn main(): void {\n    panic(\"no grammar file here\");\n}\n"));
        var (exit, output, error) = RunRaw([.. new[] { "fix", "-C", root, "--color", "never" }, .. option is null ? Array.Empty<string>() : [option]]);
        Assert.True(exit == 1, error);
        Assert.Contains("LYR-BLD0002", error);
        Assert.Contains("no grammar file here", error);
        Assert.DoesNotContain("+++", output);
        Assert.Equal(source, File.ReadAllText(Path.Combine(root, "src", "main.lyr")));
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

    private const string TwoBins = AppManifest
        + "\n[[bin]]\nname = \"one\"\nentry = \"src/one.lyr\"\n\n[[bin]]\nname = \"two\"\nentry = \"src/two.lyr\"\n";

    /// <summary>Two programs that load the same modules, or one of them a module more before: the
    /// files carry other numbers in each compilation then.</summary>
    private static string TwoPrograms(string module, string import, bool sameModules, params (string Path, string Text)[] files)
    {
        var use = $"import app.{module} {{ {import} }};\n";
        var call = $"fn main(): void {{\n    let _ = {import}();\n}}\n";
        return Package([("lyric.toml", TwoBins), ("src/extra.lyr", "pub fn extra(): int {\n    return 0;\n}\n"),
            ("src/one.lyr", use + "\n" + call),
            ("src/two.lyr", (sameModules ? "" : "import app.extra { extra };\n") + use + "\n"
                + (sameModules ? call : $"fn main(): void {{\n    let _ = extra();\n    let _ = {import}();\n}}\n")),
            .. files]);
    }

    private static int Occurrences(string text, string part) => text.Split(part).Length - 1;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_change_two_programs_ask_for_is_made_once(bool sameModules)
    {
        const string kern = "import app.semi { one };\n\npub fn count(): int {\n    var n = one();\n"
            + "    for (c in \"ab\") {\n        let _ = c;\n        n++;\n    }\n    return n;\n}\n";
        const string semi = "pub fn one(): int {\n    let n = 1\n    return n;\n}\n";
        var root = TwoPrograms("kern", "count", sameModules, ("src/kern.lyr", kern), ("src/semi.lyr", semi));

        var (_, diff, _) = RunRaw("fix", "-C", root, "--dry-run", "--color", "never");
        Assert.Equal(1, Occurrences(diff, "+    for (c in \"ab\".chars()) {\n"));
        Assert.Equal(1, Occurrences(diff, "+    let n = 1;\n"));
        Assert.DoesNotContain(".chars().chars()", diff);
        Assert.DoesNotContain(";;", diff);

        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Equal(kern.Replace("\"ab\")", "\"ab\".chars())"), File.ReadAllText(Path.Combine(root, "src", "kern.lyr")));
        Assert.Equal(semi.Replace("let n = 1\n", "let n = 1;\n"), File.ReadAllText(Path.Combine(root, "src", "semi.lyr")));
    }

    /// <summary>Two imports missing, both written after the same line.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_changes_at_one_place_that_two_programs_ask_for_both_arrive_once(bool sameModules)
    {
        const string shared = "import app.tags { tags };\n\npub fn both(): string {\n    let _ = tags();\n"
            + "    return \"a\".shout() + \"a\".whisper();\n}\n";
        var root = TwoPrograms("shared", "both", sameModules, ("src/shared.lyr", shared),
            ("src/loud.lyr", Loud),
            ("src/soft.lyr", "pub extend string {\n    pub fn whisper(): string {\n        return this + \".\";\n    }\n}\n\npub fn hush(): int {\n    return 2;\n}\n"),
            ("src/tags.lyr", "import app.loud { tag };\nimport app.soft { hush };\n\npub fn tags(): int {\n    return tag() + hush();\n}\n"));

        var (exit, _, error) = RunRaw("fix", "-C", root, "--color", "never");
        Assert.True(exit == 0, error);
        var written = File.ReadAllText(Path.Combine(root, "src", "shared.lyr"));
        Assert.Equal(1, Occurrences(written, "import app.loud;\n"));
        Assert.Equal(1, Occurrences(written, "import app.soft;\n"));
        var (again, _, said) = RunRaw("check", "-C", root, "--color", "never");
        Assert.True(again == 0, said);
    }

    /// <summary>An insertion where a replacement begins: each made where it was asked.</summary>
    [Fact]
    public void An_insertion_stays_outside_a_replacement_that_begins_at_its_place()
    {
        var file = new Lyric.Core.SourceManager().AddVirtual("t.lyr", "var x = 1;");
        var changed = Lyric.Core.SourceEdits.Apply("var x = 1;", [
            new Lyric.Core.Replacement(new Lyric.Core.Span(file, 0, 0), "pub ", Lyric.Core.Applicability.Safe),
            new Lyric.Core.Replacement(new Lyric.Core.Span(file, 0, 3), "let", Lyric.Core.Applicability.Safe),
        ]);
        Assert.Equal("pub let x = 1;", changed);
    }

    /// <summary>Whatever a finding offers: a file that would not parse afterwards is left as it
    /// was, the command says so and stops.</summary>
    [Fact]
    public void A_change_that_would_not_parse_is_not_written()
    {
        const string program = "fn main(): void {\n    let _ = 1;\n}\n";
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", program));
        var main = Path.Combine(root, "src", "main.lyr");
        CompileResult Broken()
        {
            var sources = new SourceManager();
            var file = sources.AddFromDisk(main);
            var findings = new DiagnosticEngine(sources);
            var at = program.IndexOf(';');
            findings.Report("LYR-SEM0075", Severity.Warning, new Span(file, at, at), "made up",
                [DiagnosticNote.Suggest("break it", new Replacement(new Span(file, at, at), " (", Applicability.Safe))]);
            return new CompileResult(sources, findings, null);
        }

        foreach (var dryRun in new[] { true, false })
        {
            var (output, error) = (new StringWriter(), new StringWriter());
            var exit = FixRun.Run([Broken], _ => true, root, dryRun, output, error);
            Assert.Equal(1, exit);
            Assert.Equal(program, File.ReadAllText(main));
            Assert.Contains("src/main.lyr is left as it was", error.ToString());
            Assert.Equal("", output.ToString());
        }
    }
}
