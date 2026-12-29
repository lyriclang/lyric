using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyric test</c>: the package's <c>@Test</c> functions — beside
/// the code under <c>src/</c>, and under <c>tests/</c> — built into one program and run, each in a
/// task of its own; the program's exit is the command's. Through <c>Main</c>, so in the console
/// collection.
/// </summary>
[Collection("console")]
public class TestCommandTests
{
    /// <summary>A module with a test beside its code: the test sees what is private to it.</summary>
    private const string MathModule =
        "import std.test { assertEq };\n\n"
        + "pub fn add(a: int, b: int): int {\n    return a + b;\n}\n\n"
        + "fn twice(x: int): int {\n    return x * 2;\n}\n\n"
        + "@Test\nfn twiceDoubles(): void {\n    assertEq(twice(4), 8);\n}\n";

    /// <summary>A module under tests/: a module of the package, which sees what is not private.</summary>
    private const string ArithTests =
        "import std.test { assertEq, assertTrue };\nimport app.math { add };\n\n"
        + "@Test\nfn addsTwo(): void {\n    assertEq(add(2, 3), 5);\n}\n\n"
        + "@Test\nfn holds(): void {\n    assertTrue(add(1, 1) == 2);\n}\n";

    private static string App(params (string Path, string Text)[] more) =>
        Package([("lyric.toml", AppManifest), ("src/math.lyr", MathModule), ("tests/arith.lyr", ArithTests), .. more]);

    /// <summary>The program runs in the package's directory,
    /// wherever <c>lyric</c> is called — here from the test assembly's — so a test reads its
    /// package's files by their paths in it.</summary>
    [Fact]
    public void A_test_runs_in_its_packages_directory()
    {
        var dir = App(("tests/data/greeting.txt", "hello"), ("tests/files.lyr",
            "import std.fs;\nimport std.test { assertEq };\n\n"
            + "@Test\nfn readsByThePathInThePackage(): void throws Error {\n"
            + "    assertEq(try fs.readText(\"tests/data/greeting.txt\"), \"hello\");\n}\n"));
        Assert.NotEqual(Path.GetFullPath(dir), Path.GetFullPath(Environment.CurrentDirectory));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "readsByThePathInThePackage");
        Assert.True(exit == 0, output + error);
        Assert.Contains("ok    app.tests.files.readsByThePathInThePackage", output);
    }

    [Fact]
    public void Tests_beside_the_code_and_under_tests_run_in_the_order_of_their_modules()
    {
        var dir = App();
        var (exit, output, error) = Run("test", "-C", dir);
        Assert.True(exit == 0, output + error);
        Assert.Equal("ok    app.math.twiceDoubles\nok    app.tests.arith.addsTwo\nok    app.tests.arith.holds\n\n"
                     + "3 tests: 3 passed, 0 failed, 0 skipped\n", output);
    }

    /// <summary>A module under src/ that no test imports, and that does not compile.</summary>
    private const string Broken = "pub fn broken(): int {\n    return \"no\";\n}\n";

    /// <summary>With <c>-f</c> only what the chosen tests reach is checked: the run says how many
    /// modules that leaves out, and with <c>-v</c> which.</summary>
    [Fact]
    public void A_filtered_run_checks_what_its_tests_reach_and_says_what_it_did_not()
    {
        var dir = App(("src/broken.lyr", Broken));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "adds");
        Assert.True(exit == 0, output + error);
        Assert.Contains("ok    app.tests.arith.addsTwo", output);
        Assert.Contains("1 module no chosen test reaches is not checked", error);
        Assert.DoesNotContain("app.broken", output + error);
        (exit, output, error) = Run("test", "-C", dir, "-f", "adds", "-v");
        Assert.True(exit == 0, output + error);
        Assert.Contains("app.broken", error);
    }

    /// <summary>Without <c>-f</c> a module no test reaches is checked all the same.</summary>
    [Fact]
    public void A_whole_run_refuses_a_module_no_test_reaches()
    {
        var (exit, output, error) = Run("test", "-C", App(("src/broken.lyr", Broken)));
        Assert.True(exit == 1, output + error);
        Assert.Contains("broken.lyr", error);
    }

    /// <summary>What only the lowering finds is found in a function no test calls, too: in a module
    /// a test imports by the build of the tests, in one none imports by the compilation a whole run
    /// makes of the package.</summary>
    [Theory]
    [InlineData("import app.deep { fine };\n\n@Test\nfn holds(): void {\n    fine();\n}\n")]
    [InlineData("@Test\nfn holds(): void {\n}\n")]
    public void A_whole_run_reports_what_only_lowering_finds_in_code_no_test_calls(string test)
    {
        const string deep = "pub fn fine(): void {\n}\n\nfn grow<T>(x: T, n: int): void {\n    if (n > 0) {\n"
            + "        grow([x], n - 1);\n    }\n}\n\npub fn uncalled(): void {\n    grow(1, 3);\n}\n";
        var (exit, output, error) = Run("test", "-C", App(("src/deep.lyr", deep), ("tests/deep.lyr", test)));
        Assert.True(exit == 1, output + error);
        Assert.Contains("error[LYR-SEM0197]", error);
    }

    [Fact]
    public void A_filter_that_matches_nothing_says_that_nothing_was_checked()
    {
        var (exit, output, error) = Run("test", "-C", App(), "-f", "nothing");
        Assert.True(exit == 2, output + error);
        Assert.Contains("error[LYR-CLI0003]: no test's name holds 'nothing'", error);
        Assert.Contains("2 modules no chosen test reaches are not checked", error);
    }

    /// <summary>A doc-test is a program of its own: what it imports is checked with it. The block of
    /// a <c>//!</c> comment imports nothing, so its module is not.</summary>
    [Fact]
    public void A_filtered_run_counts_what_its_doc_tests_import_as_checked()
    {
        var dir = App(
            ("src/deep.lyr", "/// Doubles.\n///\n/// ```lyric\n/// let _ = twice(2);\n/// ```\n"
                + "pub fn twice(x: int): int {\n    return x * 2;\n}\n"),
            ("src/alone.lyr", "//! A module.\n//!\n//! ```lyric\n//! let _ = 1;\n//! ```\n\npub fn one(): int {\n    return 1;\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "doc: app.", "-v");
        Assert.True(exit == 0, output + error);
        Assert.Contains("2 tests: 2 passed", output);
        Assert.Contains("3 modules no chosen test reaches are not checked", error);
        Assert.Contains("  app.alone", error);
        Assert.DoesNotContain("  app.deep", error);
    }

    [Fact]
    public void The_json_form_names_what_a_filtered_run_did_not_check()
    {
        var (exit, output, error) = Run("test", "-C", App(("src/broken.lyr", Broken)), "-f", "adds", "--json");
        Assert.True(exit == 0, output + error);
        Assert.Contains("{\"type\":\"unchecked\",\"version\":1,\"modules\":[\"app.broken\"]}", output + error);
    }

    /// <summary>What a filtered run reads from the source is what the compiler would say: a renamed
    /// <c>Test</c>, a computed field, a function an attribute macro takes away.</summary>
    [Fact]
    public void A_filtered_run_asks_the_compiler_where_the_source_does_not_say()
    {
        var dir = App(
            ("src/macros.lyr", "import std.syntax { Decl, FnDecl };\n\n"
                + "pub macro Gone(target: FnDecl): Decl[] {\n    return [];\n}\n"),
            ("tests/forms.lyr", "import app.macros { Gone };\nimport std.core { Test as Check };\n\n"
                + "@Check\nfn renamed(): void {\n}\n\n"
                + "@Check { skip = \"not \" + \"yet\" }\nfn computed(): void {\n}\n\n"
                + "@Gone\n@Test\nfn dropped(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "renamed", "-f", "computed", "-f", "dropped");
        Assert.True(exit == 0, output + error);
        Assert.Contains("ok    app.tests.forms.renamed", output);
        Assert.Contains("skip  app.tests.forms.computed: not yet", output);
        Assert.DoesNotContain("dropped", output);
    }

    [Fact]
    public void A_failed_assertion_fails_its_test_and_the_run_goes_on()
    {
        var dir = App(("tests/wrong.lyr",
            "import std.test { assertEq };\nimport app.math { add };\n\n"
            + "@Test\nfn adds(): void {\n    assertEq(add(2, 2), 5);\n}\n\n@Test\nfn after(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir);
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.wrong.adds\n      panic [LYR-RT0008]: add(2, 2) = 4, expected 5\n", output);
        Assert.Contains("ok    app.tests.wrong.after\n", output);
        Assert.EndsWith("5 tests: 4 passed, 1 failed, 0 skipped\n", output);
    }

    [Fact]
    public void An_error_that_leaves_a_test_fails_it()
    {
        var dir = App(("tests/throws.lyr",
            "@Test\nfn refuses(): void throws Error {\n    throw Exception { text = \"not today\" };\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir);
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.throws.refuses\n      error: not today\n", output);
    }

    [Fact]
    public void A_skipped_test_is_named_and_not_run()
    {
        var dir = App(("tests/later.lyr",
            "@Test { skip = \"needs a network\" }\nfn fetches(): void {\n    panic(\"ran\");\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir);
        Assert.True(exit == 0, output + error);
        Assert.Contains("skip  app.tests.later.fetches: needs a network\n", output);
        Assert.EndsWith("4 tests: 3 passed, 0 failed, 1 skipped\n", output);
    }

    /// <summary>A test a <c>@When</c> leaves out is no test of this build: not
    /// counted, not run — on the function, or on its module's header.</summary>
    [Fact]
    public void A_test_the_build_leaves_out_is_none()
    {
        var dir = App(("tests/narrow.lyr",
                "@When(target.pointerWidth == 16)\n@Test\nfn narrowOnly(): void {\n    panic(\"ran\");\n}\n"),
            ("tests/sixteen.lyr",
                "@When(target.pointerWidth == 16)\nmodule;\n\n@Test\nfn sixteenOnly(): void {\n    panic(\"ran\");\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir);
        Assert.True(exit == 0, output + error);
        Assert.Equal("ok    app.math.twiceDoubles\nok    app.tests.arith.addsTwo\nok    app.tests.arith.holds\n\n"
                     + "3 tests: 3 passed, 0 failed, 0 skipped\n", output);
    }

    [Fact]
    public void The_filter_runs_the_tests_whose_name_holds_it()
    {
        var dir = App();
        var (exit, output, error) = Run("test", "-C", dir, "-f", "adds");
        Assert.True(exit == 0, output + error);
        Assert.Equal("ok    app.tests.arith.addsTwo\n\n1 test: 1 passed, 0 failed, 0 skipped\n", output);
        // no test chosen is a wrong use of the command: exit code 2, and no run that looks like a passed one
        var (none, said, refused) = Run("test", "-C", dir, "--filter", "nothing");
        Assert.Equal(2, none);
        Assert.Equal("", said);
        Assert.Contains("error[LYR-CLI0003]: no test's name holds 'nothing'", refused);
    }

    [Fact]
    public void Several_filters_run_the_tests_that_hold_any_of_them()
    {
        var dir = App();
        var (exit, output, error) = Run("test", "-C", dir, "-f", "adds", "--filter", "holds", "--filter=twice");
        Assert.True(exit == 0, output + error);
        Assert.Equal("ok    app.math.twiceDoubles\nok    app.tests.arith.addsTwo\nok    app.tests.arith.holds\n\n"
                     + "3 tests: 3 passed, 0 failed, 0 skipped\n", output);
        var (one, said, _) = Run("test", "-C", dir, "-f", "twice", "-fadds");
        Assert.Equal(0, one);
        Assert.Contains("2 tests: 2 passed", said);
        var (none, nothing, refused) = Run("test", "-C", dir, "-f", "no", "-f", "nothing", "-f", "never");
        Assert.Equal(2, none);
        Assert.Equal("", nothing);
        Assert.Contains("error[LYR-CLI0003]: no test's name holds 'no', 'nothing' or 'never'", refused);
    }

    /// <summary>Where one of two filters chooses nothing, the tests of the other run, and the warning names the empty one: a typo among
    /// several filters is seen, and it does not take the run of the others away.</summary>
    [Fact]
    public void A_filter_that_chooses_nothing_beside_one_that_does_is_named_and_the_others_run()
    {
        var (exit, output, error) = Run("test", "-C", App(), "-f", "adds", "-f", "nothing");
        Assert.True(exit == 0, output + error);
        Assert.Equal("ok    app.tests.arith.addsTwo\n\n1 test: 1 passed, 0 failed, 0 skipped\n", output);
        Assert.Contains("warning[LYR-CLI0003]: no test's name holds 'nothing'", error);
        Assert.DoesNotContain("'adds'", error);
    }

    private const string Probe = "import std.os { exit };\nimport std.test { assertEq };\n\n"
        + "@Test\nfn first(): void {\n    assertEq(1, 1);\n}\n\n"
        + "@Test\nfn second(): void {\n    exit(0);\n}\n\n"
        + "@Test\nfn third(): void {\n    exit(3);\n}\n\n"
        + "@Test\nfn fourth(): void {\n    assertEq(1, 2);\n}\n\n"
        + "@Test\nfn last(): void {\n    assertEq(2, 2);\n}\n";

    /// <summary>A test program that ends in the middle of a test, with any exit code, is a failed run: the test is named, with what the
    /// process ended with, and the tests after it run.</summary>
    [Fact]
    public void A_test_that_ends_the_process_fails_with_its_exit_code_and_the_rest_runs()
    {
        var (exit, output, error) = Run("test", "-C", App(("tests/probe.lyr", Probe)), "-f", "probe");
        Assert.True(exit == 1, output + error);
        Assert.StartsWith("ok    app.tests.probe.first\n"
                          + "FAIL  app.tests.probe.second\n      the process ended with exit code 0 during the test\n"
                          + "FAIL  app.tests.probe.third\n      the process ended with exit code 3 during the test\n"
                          + "FAIL  app.tests.probe.fourth\n", output);
        Assert.EndsWith("ok    app.tests.probe.last\n\n5 tests: 2 passed, 3 failed, 0 skipped\n", output);
    }

    [Fact]
    public void The_json_form_of_a_run_that_a_test_ended_names_the_test_and_counts_the_run()
    {
        const string probe = "import std.os { exit };\nimport std.test { assertEq };\n\n"
            + "@Test\nfn first(): void {\n    assertEq(1, 1);\n}\n\n"
            + "@Test\nfn second(): void {\n    exit(0);\n}\n\n"
            + "@Test\nfn third(): void {\n    assertEq(1, 2);\n}\n";
        var (exit, said, error) = RunRaw("test", "-C", App(("tests/probe.lyr", probe)), "-f", "probe", "--json");
        Assert.True(exit == 1, said + error);
        Assert.Contains("{\"type\":\"test\",\"version\":1,\"name\":\"app.tests.probe.first\",\"outcome\":\"passed\"}", said);
        Assert.Contains("{\"type\":\"test\",\"version\":1,\"name\":\"app.tests.probe.second\",\"outcome\":\"failed\","
                        + "\"message\":\"the process ended with exit code 0 during the test\"}", said);
        Assert.Contains("\"name\":\"app.tests.probe.third\",\"outcome\":\"failed\"", said);
        Assert.Contains("{\"type\":\"tests\",\"version\":1,\"passed\":1,\"failed\":2,\"skipped\":0}", said);
    }

    [Fact]
    public void A_library_has_tests_and_a_package_without_any_says_so()
    {
        // App() has no src/main.lyr: a library.
        var (exit, output, error) = Run("test", "-C", App());
        Assert.True(exit == 0, output + error);
        var bare = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n}\n"));
        var (none, said, _) = Run("test", "-C", bare);
        Assert.Equal(0, none);
        Assert.Equal("no tests\n", said);
    }

    [Fact]
    public void A_refused_test_is_exit_1_and_a_build_reaches_no_test()
    {
        var dir = App(("src/main.lyr", "import app.math { add };\nimport std.io { println };\n\nfn main(): void {\n    println(f\"{add(1, 2)}\");\n}\n"),
            ("tests/broken.lyr", "@Test\nfn takes(x: int): void {\n}\n"));
        var (exit, _, error) = Run("test", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("LYR-SEM0154", error);
        Assert.Contains("a test takes no parameters", error);
        Assert.DoesNotContain('`', error);
        // The program builds: nothing of tests/ is compiled for it (15 §7).
        Assert.Equal("3\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_module_under_both_roots_is_refused()
    {
        var dir = App(("src/tests/arith.lyr", "pub fn x(): int {\n    return 1;\n}\n"));
        var (exit, _, error) = Run("test", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-RES0015]: the module 'app.tests.arith' lies under src/tests/ and under tests/", error);
    }

    [Fact]
    public void An_assertion_names_the_expression_it_got()
    {
        var dir = App(("tests/named.lyr",
            "import std.test { assertEq, assertTrue };\n\n"
            + "@Test\nfn length(): void {\n    let xs = [1, 2];\n    assertEq(xs.length(), 3);\n}\n\n"
            + "@Test\nfn literal(): void {\n    assertEq(2, 3, \"two is not three\");\n}\n\n"
            + "@Test\nfn truth(): void {\n    let n = 4;\n    assertTrue(n < 3);\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "named");
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.named.length\n      panic [LYR-RT0008]: xs.length() = 2, expected 3\n", output);
        Assert.Contains("FAIL  app.tests.named.literal\n      panic [LYR-RT0008]: got 2, expected 3: two is not three\n", output);
        Assert.Contains("FAIL  app.tests.named.truth\n      panic [LYR-RT0008]: n < 3 = false, expected true\n", output);
    }

    [Fact]
    public void Subtests_are_reported_one_by_one_and_a_failed_one_fails_its_test()
    {
        var dir = App(("tests/table.lyr",
            "import std.test { assertEq, subtest };\n\n"
            + "@Test\nfn rows(): void {\n"
            + "    subtest(\"one\") {\n        assertEq(1, 1);\n    }\n"
            + "    subtest(\"two\") {\n        assertEq(2, 3);\n    }\n"
            + "    subtest(\"three\") {\n        assertEq(3, 3);\n    }\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "table");
        Assert.True(exit == 1, output + error);
        Assert.StartsWith("ok    app.tests.table.rows/one\nFAIL  app.tests.table.rows/two\n      panic [LYR-RT0008]: got 2, expected 3\n", output);
        Assert.Contains("ok    app.tests.table.rows/three\nFAIL  app.tests.table.rows\n      1 subtest failed\n", output);
        Assert.EndsWith("1 test: 0 passed, 1 failed, 0 skipped\n", output);
    }

    [Fact]
    public void An_error_or_a_panic_that_does_not_come_fails_the_assertion()
    {
        var dir = App(("tests/expects.lyr",
            "import std.test { assertThrows, assertPanics };\n\n"
            + "class Refusal :: [Error] {\n    fn message(): string { return \"no\"; }\n}\n\n"
            + "@Test\nfn quiet(): void {\n    let _ = assertThrows(() => {\n        if (false) { throw Refusal { }; }\n    });\n}\n\n"
            + "@Test\nfn calm(): void {\n    let _ = assertPanics(() => { });\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "expects");
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.expects.quiet\n      panic [LYR-RT0008]: threw nothing, expected an error\n", output);
        Assert.Contains("FAIL  app.tests.expects.calm\n      panic [LYR-RT0008]: ended, expected a panic\n", output);
    }

    private const string Spinning = "    var n = 0;\n    while (true) {\n        n = n +% 1;\n    }\n";

    /// <summary>A test past its limit cannot be stopped from outside; the others run all the same,
    /// in a new process of the test program, and each is counted once.</summary>
    [Fact]
    public void A_test_that_outlives_its_time_fails_and_the_rest_runs()
    {
        var dir = App(("tests/slow.lyr",
            "import std.io { println };\n\n"
            + "@Test\nfn before(): void {\n    println(\"before ran\");\n}\n\n"
            + "@Test { timeout = 1 }\nfn spins(): void {\n" + Spinning + "}\n\n"
            + "@Test\nfn after(): void {\n}\n\n"
            + "@Test { timeout = 1 }\nfn spinsAgain(): void {\n" + Spinning + "}\n\n"
            + "@Test\nfn last(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "slow");
        Assert.True(exit == 1, output + error);
        Assert.Equal("before ran\nok    app.tests.slow.before\nFAIL  app.tests.slow.spins\n      timed out after 1 s\n"
                     + "ok    app.tests.slow.after\nFAIL  app.tests.slow.spinsAgain\n      timed out after 1 s\n"
                     + "ok    app.tests.slow.last\n\n5 tests: 3 passed, 2 failed, 0 skipped\n", output);
    }

    [Fact]
    public void The_json_form_counts_a_run_that_went_on_after_a_timeout_once()
    {
        var dir = App(("tests/slow.lyr",
            "@Test { skip = \"later\" }\nfn skipped(): void {\n}\n\n"
            + "@Test { timeout = 1 }\nfn spins(): void {\n" + Spinning + "}\n\n"
            + "@Test\nfn after(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "slow", "--json");
        Assert.True(exit == 1, output + error);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines, l => l.StartsWith("{\"type\":\"tests\""));
        Assert.Contains("\"passed\":1,\"failed\":1,\"skipped\":1", output);
        Assert.Equal(3, lines.Count(l => l.StartsWith("{\"type\":\"test\",")));
    }

    [Fact]
    public void A_parallel_test_that_outlives_its_time_fails_and_the_others_are_counted()
    {
        var dir = App(("tests/together.lyr",
            "@Test { parallel = true, timeout = 2 }\nfn spins(): void {\n" + Spinning + "}\n\n"
            + "@Test { parallel = true, timeout = 2 }\nfn holds(): void {\n}\n\n"
            + "@Test { parallel = true, timeout = 2 }\nfn holdsToo(): void {\n}\n\n"
            + "@Test\nfn alone(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "together");
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.together.spins\n      timed out after 2 s\n", output);
        Assert.Contains("ok    app.tests.together.holds\n", output);
        Assert.Contains("ok    app.tests.together.holdsToo\n", output);
        Assert.Contains("ok    app.tests.together.alone\n", output);
        Assert.EndsWith("4 tests: 3 passed, 1 failed, 0 skipped\n", output);
    }

    /// <summary><c>--timeout</c> is what a test without a limit of its own gets; its own goes
    /// before it, longer or shorter.</summary>
    [Fact]
    public void The_timeout_of_the_command_line_is_for_the_tests_that_name_none()
    {
        var dir = App(("tests/limits.lyr",
            "@Test\nfn spins(): void {\n" + Spinning + "}\n\n"
            + "@Test { timeout = 30 }\nfn patient(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "limits", "--timeout", "1");
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.limits.spins\n      timed out after 1 s\n", output);
        Assert.EndsWith("2 tests: 1 passed, 1 failed, 0 skipped\n", output);

        var own = App(("tests/own.lyr",
            "import std.task { sleep };\nimport std.time { Duration };\n\n"
            + "@Test { timeout = 30 }\nfn waits(): void throws Error {\n    try sleep(Duration.ofMillis(1500));\n}\n"));
        var (kept, said, wrong) = Run("test", "-C", own, "-f", "own", "--timeout=1");
        Assert.True(kept == 0, said + wrong);
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public void A_timeout_that_is_no_number_of_seconds_is_refused(string value)
    {
        var (exit, _, error) = Run("test", "-C", App(), "--timeout", value);
        Assert.Equal(2, exit);
        Assert.Contains($"'--timeout' takes a number of seconds, 0 for no limit, not '{value}'", error);
    }

    /// <summary>A doc-test is a test of the run: one past its limit fails, and the run goes on.</summary>
    [Fact]
    public void A_doc_test_that_outlives_its_time_fails()
    {
        var dir = App(("src/loops.lyr",
            "/// Loops.\n///\n/// ```lyric\n/// fn main(): void {\n///     var n = 0;\n///     while (true) {\n"
            + "///         n = n +% 1;\n///     }\n/// }\n/// ```\npub fn loops(): void {\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "loops", "--timeout", "2");
        Assert.True(exit == 1, output + error);
        Assert.Contains("timed out after 2 s", output);
        Assert.EndsWith("1 test: 0 passed, 1 failed, 0 skipped\n", output);
    }

    /// <summary>A test's attribute holds values computed while the package compiles:
    /// <c>timeout = LIMIT</c> is <c>LIMIT</c>'s value and <c>skip</c> a
    /// string built from a constant — the runner read only literals, and ran such a test with 60
    /// seconds and no reason.</summary>
    [Fact]
    public void A_tests_attribute_holds_values_computed_while_compiling()
    {
        var dir = App(("tests/computed.lyr",
            "let LIMIT = 1;\nlet WHY = \"needs\";\n\n"
            + "@Test { skip = WHY + \" a network\" }\nfn fetches(): void {\n    panic(\"ran\");\n}\n\n"
            + "@Test { timeout = LIMIT }\nfn spins(): void {\n    var n = 0;\n    while (true) {\n        n = n +% 1;\n    }\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "computed");
        Assert.True(exit == 1, output + error);
        Assert.Contains("skip  app.tests.computed.fetches: needs a network\n", output);
        Assert.Contains("FAIL  app.tests.computed.spins\n      timed out after 1 s\n", output);
    }

    /// <summary>Two tests that wait for each other: one after the other, the first would wait
    /// until its time ran out; marked <c>parallel</c>, they run at once, after the others, and their
    /// lines come in their order.</summary>
    private const string MeetingTests =
        "import std.sync { Atomic };\nimport std.task { sleep };\nimport std.time { Duration };\n\n"
        + "let a = Atomic<int>.new(0);\nlet b = Atomic<int>.new(0);\n\n"
        + "@Test { parallel = true, timeout = 5 }\nfn first(): void throws Error {\n    a.store(1);\n"
        + "    while (b.load() == 0) {\n        try sleep(Duration.ofMillis(5));\n    }\n}\n\n"
        + "@Test { parallel = true, timeout = 5 }\nfn second(): void throws Error {\n    b.store(1);\n"
        + "    while (a.load() == 0) {\n        try sleep(Duration.ofMillis(5));\n    }\n}\n\n"
        + "@Test\nfn alone(): void {\n}\n";

    [Fact]
    public void Parallel_tests_run_at_once_after_the_others()
    {
        var dir = App(("tests/meeting.lyr", MeetingTests));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "meeting");
        Assert.True(exit == 0, output + error);
        Assert.Equal("ok    app.tests.meeting.alone\nok    app.tests.meeting.first\nok    app.tests.meeting.second\n\n"
                     + "3 tests: 3 passed, 0 failed, 0 skipped\n", output);
    }

    [Fact]
    public void A_parallel_test_has_no_subtests()
    {
        var dir = App(("tests/rows.lyr",
            "import std.test { assertEq, subtest };\n\n@Test { parallel = true }\nfn table(): void {\n"
            + "    subtest(\"row\") {\n        assertEq(1, 1);\n    }\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "rows");
        Assert.True(exit == 1, output + error);
        Assert.StartsWith("FAIL  app.tests.rows.table\n      panic [LYR-RT0008]: a subtest is reported under its test, "
                          + "and a parallel test runs beside others: it has no subtests\n", output);
    }

    /// <summary>A failed assertion's further lines — the first difference of two long texts —
    /// come under its first.</summary>
    [Fact]
    public void A_long_difference_is_pointed_at_under_the_failure()
    {
        var dir = App(("tests/long.lyr",
            "import std.test { assertEq };\n\n@Test\nfn words(): void {\n"
            + "    let said = \"the quick brown fox jumps over the lazy dog\";\n"
            + "    assertEq(said, \"the quick brown fox jumps over the lazy cat\");\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "-f", "long");
        Assert.True(exit == 1, output + error);
        Assert.Contains("FAIL  app.tests.long.words\n      panic [LYR-RT0008]: said = \"the quick brown fox jumps over the lazy dog\", "
                        + "expected \"the quick brown fox jumps over the lazy cat\"\n      first difference at character 42:\n"
                        + "        …jumps over the lazy dog\"\n        …jumps over the lazy cat\"\n                             ^\n", output);
    }

    [Fact]
    public void A_file_is_no_package_to_test()
    {
        var (exit, _, error) = Run("test", "main.lyr");
        Assert.Equal(2, exit);
        Assert.Contains("'test' runs a package's tests and takes no file", error);
    }

    [Fact]
    public void No_run_builds_the_tests_and_names_the_binary()
    {
        // what a debugger launches: the program 'test' would run, run by nobody
        var dir = App(("tests/says.lyr", "import std.io { println };\n\n@Test\nfn says(): void {\n    println(\"ran\");\n}\n"));
        var (exit, output, error) = Run("test", "-C", dir, "--no-run", "-f", "says");
        Assert.True(exit == 0, output + error);
        var binary = output.TrimEnd('\n').Split('\n')[^1];
        Assert.True(File.Exists(binary), output);
        Assert.DoesNotContain("ran", output);
        Assert.DoesNotContain("1 test", output);
    }

    /// <summary><c>--target</c> as <c>build</c> and <c>run</c> take it: the tests are built for another machine and named, not run there — exit 2.</summary>
    [CrossTargetFact]
    public void A_cross_target_builds_the_tests_and_runs_none()
    {
        var dir = App();
        var other = Target.Tier1.First(t => !t.IsHost && t.Os == TargetOs.Linux);
        var (exit, output, error) = Run("test", "-C", dir, "--target", other.Triple);
        Assert.True(exit == 2, output + error);
        Assert.Contains($"'{other.Triple}' is not this machine; the binary is at", error);
        Assert.Equal("", output);
    }
}
