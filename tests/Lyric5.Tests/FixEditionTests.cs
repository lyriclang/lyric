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

    [Fact]
    public void With_an_error_left_the_changes_stay_and_the_edition_does_not_move()
    {
        const string source = Source + "class Store { var held: Slice<int>, }\nfn hold(s: Store, xs: Slice<int>): void { s.held = xs; }\n";
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

        var (exit, output, error) = RunRaw("fix", "--edition", "-C", dir, "--color", "never");

        Assert.True(exit == 1, output + error);
        Assert.Contains("LYR-SEM0246", error);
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
