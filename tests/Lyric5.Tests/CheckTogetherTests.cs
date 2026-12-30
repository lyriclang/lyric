using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>lyric check</c> of a package with several programs checks them as one compilation,
/// each module once, and says what they say one by one (spec 14 §1.1): where one compilation would
/// not, or finds an error, they are checked program by program.</summary>
[Collection("console")]
public class CheckTogetherTests
{
    private static readonly string TwoPrograms = AppManifest + "\n[[bin]]\nname = \"other\"\nentry = \"src/other.lyr\"\n";

    private const string Gear = "pub struct Gear {}\n";

    private const string Show = "pub interface Show {\n    fn show(): int;\n}\n\npub fn say<T :: [Show]>(t: T): int {\n    return t.show();\n}\n";

    /// <summary>A conformance that stands beside neither its type nor its interface.</summary>
    private const string Apart = "import app.gear { Gear };\nimport app.show { Show };\n\n"
        + "extend Gear :: [Show] {\n    fn show(): int {\n        return 1;\n    }\n}\n";

    private static string Says(string dir, out int exit, params string[] more)
    {
        // the raw error: the status lines say how the programs were checked
        var (code, _, error) = RunRaw([.. new[] { "check", "-v", "-C", dir }, .. more]);
        exit = code;
        return error;
    }

    [Fact]
    public void Programs_that_share_modules_are_checked_once()
    {
        var uses = "import app.shared { two };\n\nfn main(): void {\n    let _ = two();\n}\n";
        var dir = Package(("lyric.toml", TwoPrograms),
            ("src/shared.lyr", "pub fn two(): int {\n    let unused = 1;\n    return 2;\n}\n"),
            ("src/main.lyr", uses), ("src/other.lyr", uses));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.True(said.Contains("app v0.1.0 (2 programs)"), said);
        Assert.DoesNotContain("program by program", said);
        Assert.Single(said.Split('\n'), line => line.Contains("LYR-SEM0071"));
    }

    [Fact]
    public void The_library_is_checked_in_the_same_compilation()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n}\n"),
            ("src/lib.lyr", "/// F.\npub fn f(): void {\n}\n"));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.True(said.Contains("(1 program and its library)"), said);
        Assert.DoesNotContain("(its library)", said);
    }

    [Fact]
    public void A_program_without_main_is_refused_beside_one_that_has_it()
    {
        var dir = Package(("lyric.toml", TwoPrograms),
            ("src/main.lyr", "fn main(): void {\n}\n"), ("src/other.lyr", "pub fn start(): void {\n}\n"));
        var said = Says(dir, out var exit);
        Assert.Equal(1, exit);
        Assert.True(said.Contains("other.lyr"), said);
    }

    /// <summary>The second program's conformance is not the first one's: in one compilation it
    /// would be, and the first would lose its error.</summary>
    [Fact]
    public void A_conformance_that_stands_apart_in_one_program_takes_no_error_from_another()
    {
        var dir = Package(("lyric.toml", TwoPrograms), ("src/gear.lyr", Gear), ("src/show.lyr", Show), ("src/apart.lyr", Apart),
            ("src/main.lyr", "import app.gear { Gear };\nimport app.show { say };\n\nfn main(): void {\n    let _ = say(Gear {});\n}\n"),
            ("src/other.lyr", "import app.apart;\nimport app.gear { Gear };\nimport app.show { say };\n\nfn main(): void {\n    let _ = say(Gear {});\n}\n"));
        var said = Says(dir, out var exit);
        Assert.Equal(1, exit);
        Assert.True(said.Contains("main.lyr"), said);
        Assert.True(said.Contains("program by program: the conformance of 'Gear' to 'Show'"), said);
    }

    [Theory]
    // the same conformance written in each program
    [InlineData("extend Gear :: [Show] {\n    fn show(): int {\n        return 1;\n    }\n}\n")]
    // and the same member of an extension
    [InlineData("extend Gear {\n    fn size(): int {\n        return 1;\n    }\n}\n")]
    public void Two_programs_may_each_extend_a_shared_type_alike(string extension)
    {
        var source = "import app.gear { Gear };\nimport app.show { Show };\n\n" + extension + "\nfn main(): void {\n    let _ = Gear {};\n}\n";
        var dir = Package(("lyric.toml", TwoPrograms), ("src/gear.lyr", Gear), ("src/show.lyr", Show),
            ("src/main.lyr", source), ("src/other.lyr", source));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.DoesNotContain("error[LYR-SEM0133]", said);
        Assert.DoesNotContain("error[LYR-SEM0121]", said);
    }

    /// <summary>Checked one by one, each program renders for itself: what is over the limit is one
    /// count all the same.</summary>
    [Fact]
    public void Programs_checked_one_by_one_say_one_count_of_what_is_not_shown()
    {
        static string Wrong(string prefix) =>
            string.Concat(Enumerable.Range(0, 3).Select(i => $"pub fn {prefix}{i}(): int {{\n    return true;\n}}\n\n"));
        var dir = Package(("lyric.toml", TwoPrograms),
            ("src/show.lyr", "pub interface Show {\n    fn show(): int;\n}\n\nextend int :: [Show] {\n    fn show(): int {\n        return this;\n    }\n}\n"),
            ("src/main.lyr", "import app.show { Show };\n\nfn main(): void {\n    let _ = 3.show();\n}\n\n" + Wrong("a")),
            ("src/other.lyr", "fn main(): void {\n    let _ = 3.show();\n}\n\n" + Wrong("b")));
        var said = Says(dir, out var exit, "--max-errors", "2");
        Assert.True(exit == 1, said);
        Assert.True(said.Contains("program by program: "), said);
        Assert.True(said.Split("not shown").Length == 2, said);
        Assert.Contains("note: 5 more errors not shown", said);
    }

    [Fact]
    public void A_conformance_beside_its_type_keeps_the_programs_together()
    {
        var dir = Package(("lyric.toml", TwoPrograms), ("src/show.lyr", Show),
            ("src/wheel.lyr", "import app.show { Show };\n\npub struct Wheel :: [Show] {\n    pub fn show(): int {\n        return 2;\n    }\n}\n"),
            ("src/main.lyr", "fn main(): void {\n}\n"),
            ("src/other.lyr", "import app.show { say };\nimport app.wheel { Wheel };\n\nfn main(): void {\n    let _ = say(Wheel {});\n}\n"));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.DoesNotContain("program by program", said);
    }

    /// <summary>A conformance is met wherever its block is loaded, imported or not: in one
    /// compilation the second program would call what it alone does not have.</summary>
    [Fact]
    public void A_conformance_beside_its_interface_keeps_apart_a_program_that_does_not_load_it()
    {
        var dir = Package(("lyric.toml", TwoPrograms),
            ("src/show.lyr", "pub interface Show {\n    fn show(): int;\n}\n\nextend int :: [Show] {\n    fn show(): int {\n        return this;\n    }\n}\n"),
            ("src/main.lyr", "import app.show { Show };\n\nfn main(): void {\n    let _ = 3.show();\n}\n"),
            ("src/other.lyr", "fn main(): void {\n    let _ = 3.show();\n}\n"));
        var said = Says(dir, out var exit);
        Assert.True(exit == 1, said);
        Assert.True(said.Contains("program by program: 'show' of the conformance of 'int' to 'Show'"), said);
        Assert.True(said.Contains("other.lyr"), said);
    }

    /// <summary>Where the method is called only by code that loads its block, one compilation
    /// says the same — a method of the same name on another type is not the block's.</summary>
    [Fact]
    public void A_conformance_beside_its_interface_that_is_called_where_it_is_loaded_keeps_the_programs_together()
    {
        var dir = Package(("lyric.toml", TwoPrograms), ("src/gear.lyr", Gear),
            ("src/shout.lyr", "import app.gear { Gear };\n\npub interface Shout {\n    fn shout(): int;\n}\n\nextend Gear :: [Shout] {\n    fn shout(): int {\n        return 1;\n    }\n}\n"),
            ("src/main.lyr", "import app.gear { Gear };\nimport app.shout;\n\nfn main(): void {\n    let _ = Gear {}.shout();\n}\n"),
            ("src/other.lyr", "struct Horn {\n    pub fn shout(): int {\n        return 2;\n    }\n}\n\nfn main(): void {\n    let _ = Horn {}.shout();\n}\n"));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.DoesNotContain("program by program", said);
    }

    private const string Broken = "pub fn two(): int {\n    return \"two\";\n}\n";

    private const string UsesBroken = "import app.shared { two };\n\nfn main(): void {\n    let _ = two();\n}\n";

    [Fact]
    public void An_error_in_a_shared_module_is_said_once_and_nothing_is_checked_again()
    {
        var dir = Package(("lyric.toml", TwoPrograms), ("src/shared.lyr", Broken),
            // an extension one program alone loads, of a name nothing else has
            ("src/loud.lyr", "pub extend string {\n    pub fn shout(): string {\n        return this;\n    }\n}\n"),
            ("src/main.lyr", "import app.loud;\n" + UsesBroken), ("src/other.lyr", UsesBroken));
        var said = Says(dir, out var exit);
        Assert.True(exit == 1, said);
        Assert.DoesNotContain("program by program", said);
        Assert.DoesNotContain("app v0.1.0 (src", said);
        Assert.Single(said.Split('\n'), line => line.Contains("error[LYR-"));
    }

    [Theory]
    // two extensions of one name, each loaded by one program
    [InlineData("pub extend Gear {\n    pub fn name(): int {\n        return 1;\n    }\n}\n", "'LYR-SEM0121' may come from")]
    // and one C symbol, exported by each
    [InlineData("@Export(\"same\")\npub fn exported(): void {\n}\n", "'LYR-SEM0099' may come from")]
    public void An_error_only_one_compilation_would_make_is_not_said(string declares, string why)
    {
        var source = "import app.gear { Gear };\n" + declares + "\n";
        var dir = Package(("lyric.toml", TwoPrograms), ("src/gear.lyr", Gear), ("src/first.lyr", source), ("src/second.lyr", source),
            ("src/main.lyr", "import app.first;\n\nfn main(): void {\n}\n"), ("src/other.lyr", "import app.second;\n\nfn main(): void {\n}\n"));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.True(said.Contains("program by program: "), said);
        Assert.True(said.Contains(why), said);
    }
}
