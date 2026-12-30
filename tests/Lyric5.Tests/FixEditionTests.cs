using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>lyric fix --edition</c> marks the views a package writes through with <c>mut</c>,
/// down the chain of calls, and no others.</summary>
[Collection("console")]
public class FixEditionTests
{
    private const string Source = """
        fn zero(xs: Slice<int>): void { xs[0] = 0; }
        fn pass(xs: Slice<int>): void { zero(xs[1..]); }
        fn order(xs: Slice<int>): void { xs.sort(); }
        fn first(xs: Slice<int>): int { return xs[0]; }
        fn main(): void { let a = [3, 2, 1]; pass(a); order(a); let _ = first(a); }

        """;

    private static string Text(string dir, string file) => File.ReadAllText(Path.Combine(dir, file));

    [Fact]
    public void Fix_edition_adds_mut_where_a_view_is_written_and_sets_the_edition()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        var written = Text(dir, "src/main.lyr");
        Assert.Contains("fn zero(xs: Slice<mut int>)", written);
        Assert.Contains("fn pass(xs: Slice<mut int>)", written);
        Assert.Contains("fn order(xs: Slice<mut int>)", written);
        Assert.Contains("fn first(xs: Slice<int>)", written);
        Assert.Contains("edition = \"5.4\"", Text(dir, "lyric.toml"));
    }

    [Fact]
    public void A_dry_run_writes_nothing()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Source));

        var (_, output, error) = RunRaw("fix", "--edition", "--dry-run", "-C", dir, "--color", "never");

        Assert.Contains("Slice<mut int>", output);
        Assert.DoesNotContain("mut", Text(dir, "src/main.lyr"));
        Assert.DoesNotContain("edition", Text(dir, "lyric.toml"));
    }

    private const string Keeping = "pub class Store { var held: ?Slice<int> = null,\n"
        + "    fn put(xs: Slice<int>): void { this.held = xs; }\n}\n"
        + "fn middle(s: Store, xs: Slice<int>): void { s.put(xs); }\n"
        + "pub fn outer(s: Store, xs: Slice<int>): void { middle(s, xs); }\n"
        + "interface Sink { fn take(xs: Slice<int>): void; }\n"
        + "class Kept :: [Sink] { var held: ?Slice<int> = null,\n"
        + "    fn take(xs: Slice<int>): void { xs[0] = 1; this.held = xs; }\n}\n"
        + "class Cell { var shown: Slice<int>,\n"
        + "    fn keepIn(c: Holder): void { c.cell = this; }\n}\n"
        + "class Holder { var cell: ?Cell = null, }\n"
        + "fn run(f: fn(Slice<int>) -> void, xs: Slice<int>): void { }\n"
        + "fn wire(s: Store): void { let f: fn(Slice<int>) -> void = (xs: Slice<int>) => s.put(xs); }\n"
        + "fn main(): void { }\n";

    [Fact]
    public void Keep_is_written_along_the_calls_into_interfaces_and_function_types()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Keeping));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        var written = Text(dir, "src/main.lyr");
        Assert.Contains("fn put(keep xs: Slice<int>)", written);
        Assert.Contains("fn middle(s: Store, keep xs: Slice<int>)", written);
        Assert.Contains("pub fn outer(s: Store, keep xs: Slice<int>)", written);
        Assert.Contains("fn take(keep xs: Slice<mut int>): void; }", written);
        Assert.Contains("fn take(keep xs: Slice<mut int>): void { xs[0] = 1;", written);
        Assert.Contains("fn(keep Slice<int>) -> void = (keep xs: Slice<int>) =>", written);
        Assert.Contains("1 of them in 'pub' signatures", error);

        var again = RunRaw("fix", "--edition", "-C", dir, "--color", "never");
        Assert.True(again.Exit == 0, again.Out + again.Err);
        Assert.Equal(written, Text(dir, "src/main.lyr"));
    }

    // the interface is std's: its signature stays, and no 'keep' is written under it
    [Fact]
    public void Another_packages_interface_keeps_its_message()
    {
        const string source = "import std.io { Writer, IoError };\nimport std.task { Cancelled };\n\n"
            + "class Held :: [Writer] { var last: ?Slice<uint8> = null,\n"
            + "    mut fn write(from: Slice<uint8>): int throws [IoError, Cancelled] { this.last = from; return from.length(); }\n}\n"
            + "fn main(): void { }\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Contains("LYR-SEM0246", error);
        Assert.DoesNotContain("keep from", Text(dir, "src/main.lyr"));
    }

    [Fact]
    public void A_c_function_pointer_is_never_borrowed_and_a_function_value_is()
    {
        const string source = "type Hook = extern \"C\" fn(int) -> void;\n"
            + "struct Pair { var hook: Hook, }\n"
            + "class Store { var c: ?Hook = null, var pair: ?Pair = null, var run: ?fn(int) -> void = null, }\n"
            + "fn c(s: Store, hook: Hook, more: ?Hook, pair: Pair): void { s.c = hook; s.c = more; s.pair = pair; }\n"
            + "fn lyr(s: Store, run: fn(int) -> void): void { s.run = run; }\n"
            + "fn main(): void { }\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        var written = Text(dir, "src/main.lyr");
        Assert.Contains("fn c(s: Store, hook: Hook, more: ?Hook, pair: Pair)", written);
        Assert.Contains("fn lyr(s: Store, keep run: fn(int) -> void)", written);
    }

    private const string Holding = "struct Hold { bytes: Slice<uint8>, }\nclass Keeper { var s: ?Hold = null, }\n";

    [Fact]
    public void Keep_is_written_at_a_lambdas_parameter_where_no_type_is_expected()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Holding
            + "fn main(): void { let k = Keeper { }; let f = (bytes: Slice<uint8>) => { var m = k; m.s = Hold { bytes = bytes }; }; }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("(keep bytes: Slice<uint8>)", Text(dir, "src/main.lyr"));
    }

    // the type is written without 'keep': one at the lambda would promise more than it
    [Theory]
    [InlineData("(bytes: Slice<uint8>) => { var m = k; m.s = Hold { bytes = bytes }; }")]
    [InlineData("bytes => { var m = k; m.s = Hold { bytes = bytes }; }")]
    public void No_keep_is_offered_at_a_lambda_whose_type_has_none(string lambda)
    {
        var dir = Package(("lyric.toml", "[package]\nname = \"app\"\nversion = \"0.1.0\"\nedition = \"5.4\"\n"),
            ("src/main.lyr", Holding + $"fn main(): void {{ let k = Keeper {{ }}; let f: fn(Slice<uint8>) -> void = {lambda}; }}\n"));

        var (exit, output, error) = RunRaw("check", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Contains("LYR-SEM0246", error);
        Assert.DoesNotContain("say 'keep bytes'", error);
        Assert.Contains("keep a copy", error);
    }

    // the tests move with the package: a helper there hands a view to a 'keep' parameter
    [Fact]
    public void The_tests_are_migrated_with_the_package()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", "pub class Store { pub var held: Slice<int>, }\npub fn put(s: Store, xs: Slice<int>): void { s.held = xs; }\nfn main(): void { }\n"),
            ("tests/store.lyr", "import app.main { Store, put };\n\nfn hand(s: Store, xs: Slice<int>): void { put(s, xs); }\n\n"
                + "@Test\nfn holds(): void {\n    let a = [1];\n    hand(Store { held = a[0..1] }, a[0..1]);\n}\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("Pass 1: ", error);
        Assert.Contains("keep xs: Slice<int>", Text(dir, "tests/store.lyr"));
        Assert.Equal(0, RunRaw("test", "-C", dir, "--color", "never").Exit);
    }

    // a chain of calls is one pass, however long, and so is the whole package one reading
    [Fact]
    public void A_long_chain_of_keep_takes_one_pass_that_changes()
    {
        const int depth = 30;
        var steps = string.Concat(Enumerable.Range(0, depth).Select(i =>
            $"pub fn step{i}(s: Store, xs: Slice<int>): void {{ {(i == depth - 1 ? "s.held = xs;" : $"step{i + 1}(s, xs);")} }}\n"));
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", "pub class Store { pub var held: Slice<int>, }\n" + steps + "fn main(): void { }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains($"Pass 1: {depth} changes", error);
        Assert.DoesNotContain("Pass 2", error);
    }

    // a keep the implementation will say is the interface's too, and its callers', in the same pass
    [Fact]
    public void Keep_reaches_an_interfaces_callers_in_the_pass_that_finds_it()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr",
            "pub class Store { pub var held: Slice<int>, }\npub interface Sink { fn put(s: Store, xs: Slice<int>): void; }\n"
            + "pub class Last :: Sink { pub fn put(s: Store, xs: Slice<int>): void { s.held = xs; } }\n"
            + "pub fn through(k: Sink, s: Store, xs: Slice<int>): void { k.put(s, xs); }\n"
            + "pub fn outer(k: Sink, s: Store, xs: Slice<int>): void { through(k, s, xs); }\nfn main(): void { }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        // the class, 'through' and 'outer' at once; the interface's own word one pass later
        Assert.Contains("Pass 1: 3 changes", error);
        Assert.Contains("Pass 2: 1 change in", error);
        Assert.DoesNotContain("Pass 3", error);
    }

    [Fact]
    public void A_long_chain_of_mut_takes_one_pass_that_changes()
    {
        const int depth = 30;
        var steps = string.Concat(Enumerable.Range(0, depth).Select(i =>
            $"pub fn step{i}(xs: Slice<int>): void {{ {(i == depth - 1 ? "xs[0] = 1;" : $"step{i + 1}(xs);")} }}\n"));
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", steps + "fn main(): void { }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains($"Pass 1: {depth} changes", error);
        Assert.DoesNotContain("Pass 2", error);
    }

    // an unused import is no matter of the edition: it stays, and the run says where to take it out
    [Fact]
    public void A_migration_leaves_other_safe_changes_to_a_plain_fix()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr",
            "import std.io { println };\n\npub fn put(xs: Slice<int>): void { xs[0] = 1; }\nfn main(): void { }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("import std.io { println };", Text(dir, "src/main.lyr"));
        Assert.Contains("Slice<mut int>", Text(dir, "src/main.lyr"));
        Assert.Contains("1 other finding has a safe change: 'lyric fix' makes it", error);
    }

    [Fact]
    public void Plain_fix_writes_no_keep()
    {
        var dir = Package(("lyric.toml", AppManifest + "edition = \"5.4\"\n"), ("src/main.lyr", Keeping));

        var (exit, output, error) = RunRaw("fix", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Equal(Keeping, Text(dir, "src/main.lyr").ReplaceLineEndings("\n"));
    }

    [Fact]
    public void With_an_error_left_the_changes_stay_and_the_edition_does_not_move()
    {
        const string source = Source + "class Reader { var bytes: Slice<int>, fn take(): Slice<int> { return this.bytes[0..1]; } }\n"
            + "fn again(r: Reader): void { let a = [1, 2]; var head = a[0..2]; head[0] = 5; head = r.take(); }\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Contains("LYR-SEM0247", error);
        Assert.Contains("write 'edition = \"5.4\"' under [package] yourself", error);
        Assert.Contains("fn zero(xs: Slice<mut int>)", Text(dir, "src/main.lyr"));
        Assert.DoesNotContain("edition", Text(dir, "lyric.toml"));
        // what was written builds where the edition still is
        var (checkedExit, checkedOutput, checkedError) = RunRaw("check", "-C", dir, "--color", "never");
        Assert.True(checkedExit == 0, checkedOutput + checkedError);
    }

    [Fact]
    public void A_package_that_does_not_build_is_left_as_it_is()
    {
        const string source = Source + "fn broken(): void { let s: string = 5; }\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Contains("Nothing changed", error);
        Assert.Equal(source, Text(dir, "src/main.lyr").ReplaceLineEndings("\n"));
        Assert.DoesNotContain("edition", Text(dir, "lyric.toml"));
    }

    [Fact]
    public void An_interface_is_lifted_to_mut_with_its_implementation()
    {
        const string source = "import std.io { println };\n\ninterface Fill { fn go(xs: Slice<int>): void; }\n"
            + "class K :: [Fill] { fn go(xs: Slice<int>): void { xs[0] = 7; } }\n"
            + "fn use<F :: [Fill]>(f: F, xs: Slice<int>): void { f.go(xs); }\n\n"
            + "fn main(): void { let a = [1]; use(K {}, a[..]); println(f\"{a[0]}\"); }\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        var fixedSource = Text(dir, "src/main.lyr");
        Assert.Contains("interface Fill { fn go(xs: Slice<mut int>): void; }", fixedSource);
        Assert.Contains("fn use<F :: [Fill]>(f: F, xs: Slice<mut int>)", fixedSource);
    }

    [Fact]
    public void A_library_alone_is_moved_too()
    {
        var dir = Package(("lyric.toml", "[package]\nname = \"geo\"\nversion = \"1.0.0\"\n"),
            ("src/lib.lyr", "pub fn zero(xs: Slice<int>): void { xs[0] = 0; }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("pub fn zero(xs: Slice<mut int>)", Text(dir, "src/lib.lyr"));
        Assert.Contains("edition = \"5.4\"", Text(dir, "lyric.toml"));
    }

    // two programs read one module and ask for the same 'mut'; only one reads the other
    [Fact]
    public void Two_programs_asking_one_change_get_it_once()
    {
        var dir = Package(
            ("lyric.toml", "[package]\nname = \"two\"\nversion = \"1.0.0\"\n[[bin]]\nname = \"a\"\nentry = \"src/a.lyr\"\n"
                + "[[bin]]\nname = \"b\"\nentry = \"src/b.lyr\"\n"),
            ("src/shared.lyr", "pub fn zero(xs: Slice<int>): void { xs[0] = 0; }\n"),
            ("src/extra.lyr", "import two.shared { zero };\npub fn twice(xs: Slice<int>): void { zero(xs); }\n"),
            ("src/a.lyr", "import two.shared { zero };\nfn main(): void { let a = [1]; zero(a[..]); }\n"),
            ("src/b.lyr", "import two.extra { twice };\nfn main(): void { let a = [1]; twice(a[..]); }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("fn zero(xs: Slice<mut int>)", Text(dir, "src/shared.lyr"));
        Assert.Contains("fn twice(xs: Slice<mut int>)", Text(dir, "src/extra.lyr"));
        Assert.DoesNotContain("mut mut", Text(dir, "src/shared.lyr") + Text(dir, "src/extra.lyr"));
    }

    // no program imports the module: it is the library's beside them
    [Fact]
    public void The_library_beside_the_programs_is_moved_too()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", "fn main(): void { }\n"),
            ("src/lib.lyr", "pub fn zero(xs: Slice<int>): void { xs[0] = 0; }\n"));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("pub fn zero(xs: Slice<mut int>)", Text(dir, "src/lib.lyr"));
    }

    private const string Reader = "import std.io { println };\n\nclass Reader { var bytes: Slice<int>,\n"
        + "    fn take(): Slice<int> { return this.bytes[0..1]; }\n}\n\n"
        + "fn show(xs: Slice<int>): void { println(f\"{xs[0]}\"); }\n\n";

    [Fact]
    public void A_local_that_takes_a_reading_view_is_told_so_and_the_reader_stays()
    {
        const string source = Reader + "fn main(): void {\n    let a = [1, 2];\n    let r = Reader { bytes = a[..] };\n"
            + "    var head = a[0..2];\n    show(head);\n    head = r.take();\n    println(f\"{head[0]} {head.length()}\");\n"
            + "    for (x in head) { show(head); }\n}\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 0, output + error);
        Assert.Contains("var head: Slice<int> = a[0..2];", Text(dir, "src/main.lyr"));
        Assert.Contains("fn take(): Slice<int>", Text(dir, "src/main.lyr"));
    }

    [Fact]
    public void A_local_that_is_written_through_is_left_to_the_reader()
    {
        const string source = Reader + "fn main(): void {\n    let a = [1, 2];\n    let r = Reader { bytes = a[..] };\n"
            + "    var head = a[0..2];\n    head[0] = 5;\n    head = r.take();\n    show(head);\n}\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Contains("say that 'head' only reads", error);
        Assert.Contains("fn take(): Slice<int>", Text(dir, "src/main.lyr"));
        Assert.Contains("var head = a[0..2];", Text(dir, "src/main.lyr"));
    }

    [Fact]
    public void Plain_fix_leaves_the_signatures_alone()
    {
        var dir = Package(("lyric.toml", AppManifest + "edition = \"5.4\"\n"), ("src/main.lyr", Source));

        RunRaw("fix", "-C", dir, "--color", "never");

        Assert.DoesNotContain("mut", Text(dir, "src/main.lyr"));
    }
}
