using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What a build that stays in its process does not take in its model: a change to the manifest and a file that comes or goes is a
/// build of the whole program, said as such, and a change to a module's text is not. Where it is not sure, it builds whole.
/// </summary>
[Collection("console")]
public class WatchFallbackTests
{
    private static string Build(string dir, CarriedProgram carried)
    {
        var project = Project.ProgramsOf(dir)![0];
        var said = new StringWriter();
        var (exit, _) = Pipeline.Build(new BuildRequest(project, BuildProfile.Of(Profile.Debug), Target.Host, CCompiler.Locate()!,
            Lyric5.Program.DisplayVersion()) { Carried = carried }, said);
        Assert.True(exit == 0, said.ToString());
        return said.ToString();
    }

    [Fact]
    public void A_manifest_that_changes_and_a_file_that_comes_make_the_whole_program_again_and_an_edit_of_a_module_does_not()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "import std.io { println };\n\nfn main(): void {\n    println(\"a\");\n}\n"));
        var carried = new CarriedProgram();
        Build(dir, carried);
        Assert.Equal((1, 0), (carried.Whole, carried.Carried));

        File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), "import std.io { println };\n\nfn main(): void {\n    println(\"b\");\n}\n");
        Build(dir, carried);
        Assert.Equal((1, 1), (carried.Whole, carried.Carried));

        File.WriteAllText(Path.Combine(dir, "lyric.toml"), AppManifest.Replace("0.1.0", "0.1.1"));
        File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), "import std.io { println };\n\nfn main(): void {\n    println(\"c\");\n}\n");
        Build(dir, carried);
        Assert.Equal(2, carried.Whole);

        File.WriteAllText(Path.Combine(dir, "src", "other.lyr"), "pub fn unused(): int {\n    return 1;\n}\n");
        File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), "import std.io { println };\n\nfn main(): void {\n    println(\"d\");\n}\n");
        Build(dir, carried);
        Assert.Equal(3, carried.Whole);
        Assert.Contains("manifests or the files", carried.WhyWhole);
    }
}
