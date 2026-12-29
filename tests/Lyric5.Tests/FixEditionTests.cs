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
    public void Plain_fix_leaves_the_signatures_alone()
    {
        var dir = Package(("lyric.toml", AppManifest + "edition = \"5.4\"\n"), ("src/main.lyr", Source));

        RunRaw("fix", "-C", dir, "--color", "never");

        Assert.DoesNotContain("mut", Text(dir, "src/main.lyr"));
    }
}
