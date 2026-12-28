using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>lyric check</c> of a package with several programs checks them as one compilation,
/// each module once, and says what they say one by one (spec 14 §1.1): where one compilation would
/// not, or finds an error, they are checked program by program.</summary>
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
        Assert.DoesNotContain("LYR-SEM0133", said);
        Assert.DoesNotContain("LYR-SEM0121", said);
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

    /// <summary>What <c>conformances</c> answers is what one program sees: a block beside an
    /// interface only one of them imports keeps them apart.</summary>
    [Fact]
    public void Asking_for_a_types_conformances_keeps_programs_apart()
    {
        var dir = Package(("lyric.toml", TwoPrograms), ("src/gear.lyr", Gear),
            ("src/shout.lyr", "import app.gear { Gear };\n\npub interface Shout {\n    fn shout(): int;\n}\n\nextend Gear :: [Shout] {\n    fn shout(): int {\n        return 1;\n    }\n}\n"),
            ("src/main.lyr", "import app.gear { Gear };\nimport std.meta { conformances };\n\nfn main(): void {\n    let _ = comptime conformances<Gear>().length();\n}\n"),
            ("src/other.lyr", "import app.shout;\n\nfn main(): void {\n}\n"));
        var said = Says(dir, out var exit);
        Assert.True(exit == 0, said);
        Assert.True(said.Contains("program by program"), said);
    }
}
