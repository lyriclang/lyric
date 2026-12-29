using Lyric.Compiler;
using Lyric5.Build;
using Lyric.Resolver;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The edition is its package's (<c>[package] edition</c>): a program holds packages of several,
/// each read in its own, whatever imports it. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class EditionTests
{
    private static string App(string app, string dependency) => Package(
        ("app/lyric.toml", $"[package]\nname = \"app\"\nversion = \"0.1.0\"\n{app}\n[dependencies]\ndep = {{ path = \"../dep\" }}\n"),
        ("app/src/main.lyr", "import std.io { println };\nimport dep { answer };\n\nfn main(): void {\n    println(answer());\n}\n"),
        ("dep/lyric.toml", $"[package]\nname = \"dep\"\nversion = \"0.1.0\"\n{dependency}"),
        ("dep/src/lib.lyr", "pub fn answer(): int {\n    return 42;\n}\n"));

    [Theory]
    [InlineData("edition = \"5.4\"\n", "", "5.4", "5")]
    [InlineData("", "edition = \"5.4\"\n", "5", "5.4")]
    public void Each_package_is_read_in_its_own_edition(string app, string dependency, string expectedApp, string expectedDep)
    {
        var dir = Path.Combine(App(app, dependency), "app");
        var result = Pipeline.Check(Project.ProgramsOf(dir)![0]);
        Assert.True(result.Ok);

        var compilation = result.Model!.Compilation;
        string Of(string module) => compilation.EditionOf(compilation.Modules.Single(m => m.FullName == module));
        Assert.Equal(expectedApp, Of("app.main"));
        Assert.Equal(expectedDep, Of("dep"));
        Assert.Equal(Editions.Std, Of("std.io"));

        Assert.Equal("42\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_file_outside_every_package_is_read_in_the_newest_edition()
    {
        var result = SourceCompiler.Check(ScriptSource.FromText("one", "fn main(): void { }\n"));
        Assert.True(result.Ok);
        var compilation = result.Model!.Compilation;
        Assert.Equal(Editions.Newest, compilation.EditionOf(compilation.Entry!));
    }

    [Fact]
    public void Env_names_the_edition_of_the_package()
    {
        var dir = Path.Combine(App("edition = \"5.4\"\n", ""), "app");
        var (exit, output, error) = Run("env", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Matches(@"edition\s+5\.4\s", output);
    }
}
