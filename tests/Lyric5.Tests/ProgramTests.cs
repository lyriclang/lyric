using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A package's programs: its <c>src/main.lyr</c> and each
/// <c>[[bin]]</c>; <c>build</c> builds every one, <c>run</c> and <c>--emit</c> the one <c>--bin</c>
/// names, else <c>src/main.lyr</c>'s, else the only one. And the toolchain a package asks
/// for. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class ProgramTests
{
    private static string Says(string word) => $"import std.io {{ println }};\n\nfn main(): void {{\n    println(\"{word}\");\n}}\n";

    private static string Bins(params (string Name, string Entry)[] bins) =>
        string.Concat(bins.Select(b => $"\n[[bin]]\nname = \"{b.Name}\"\nentry = \"{b.Entry}\"\n"));

    private static string Binary(string dir, string name, string profile = "debug")
    {
        var host = Target.Host;
        return Path.Combine(dir, "out", profile, host.Triple, name + host.ExecutableSuffix);
    }

    [Fact]
    public void A_manifest_names_its_programs()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"), ("gen", "src/cli/gen.lyr"))));
        var manifest = Manifest.Read(Path.Combine(dir, "lyric.toml"));
        Assert.Equal(
            [new Binary("tool", Path.GetFullPath(Path.Combine(dir, "src", "tool.lyr")), 5),
             new Binary("gen", Path.GetFullPath(Path.Combine(dir, "src", "cli", "gen.lyr")), 9)],
            manifest.Binaries);
    }

    [Theory]
    [InlineData("\n[[bin]]\nname = \"tool\"\n", "LYR-PKG0002", "[[bin]] 'tool' needs an entry")]
    [InlineData("\n[[bin]]\nentry = \"src/tool.lyr\"\n", "LYR-PKG0002", "[[bin]] needs a name")]
    [InlineData("\n[[bin]]\nname = \"Tool\"\nentry = \"src/tool.lyr\"\n", "LYR-PKG0002", "[[bin]] needs a name")]
    [InlineData("\n[[bin]]\nname = \"tool\"\nentry = \"tools/tool.lyr\"\n", "LYR-PKG0002", "which is no module of the package")]
    [InlineData("\n[[bin]]\nname = \"tool\"\nentry = \"src/tool.txt\"\n", "LYR-PKG0002", "which is no module of the package")]
    [InlineData("\n[[bin]]\nname = \"tool\"\nentry = \"src/a.lyr\"\n\n[[bin]]\nname = \"tool\"\nentry = \"src/b.lyr\"\n", "LYR-PKG0002", "two programs are named 'tool'")]
    [InlineData("\n[[bin]]\nname = \"tool\"\nentry = \"src/tool.lyr\"\npath = \"x\"\n", "LYR-PKG0003", "[[bin]] has no key 'path'")]
    [InlineData("\n[bin]\nname = \"tool\"\n", "LYR-PKG0002", "[[bin]] is an array of tables")]
    public void A_program_of_the_manifest_is_checked(string bins, string code, string why)
    {
        var dir = Package(("lyric.toml", AppManifest + bins));
        var e = Assert.Throws<ManifestException>(() => Manifest.Read(Path.Combine(dir, "lyric.toml")));
        Assert.Equal(code, e.Code);
        Assert.Contains(why, e.Message);
    }

    /// <summary>A <c>[[bin]]</c> named like the package while <c>src/main.lyr</c> is the package's.</summary>
    [Fact]
    public void A_program_is_named_once()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("app", "src/other.lyr"))), ("src/main.lyr", Says("app")), ("src/other.lyr", Says("other")));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-PKG0002]: two programs are named 'app' — src/main.lyr is 'app's", error);
    }

    /// <summary>A <c>[[bin]]</c> named like the package that enters at <c>src/main.lyr</c> says
    /// what the package says already: one program. Said twice, it is two of a name.</summary>
    [Fact]
    public void The_package_s_own_program_may_be_written_as_a_bin()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("app", "src/main.lyr"))), ("src/main.lyr", Says("app")));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Single(Project.ProgramsOf(dir)!);
        Assert.Equal("app\n", ProcessRunner.Run(Binary(dir, "app"), [], TimeSpan.FromMinutes(1)).Stdout.Replace("\r\n", "\n"));

        var twice = Package(("lyric.toml", AppManifest + Bins(("app", "src/main.lyr"), ("app", "src/main.lyr"))), ("src/main.lyr", Says("app")));
        var (refused, _, why) = Run("build", "-C", twice);
        Assert.Equal(1, refused);
        Assert.Contains("error[LYR-PKG0002]: two programs are named 'app'", why);
    }

    [Fact]
    public void Build_builds_every_program()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"))), ("src/main.lyr", Says("app")), ("src/tool.lyr", Says("tool")));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Equal("app\n", ProcessRunner.Run(Binary(dir, "app"), [], TimeSpan.FromMinutes(1)).Stdout.Replace("\r\n", "\n"));
        Assert.Equal("tool\n", ProcessRunner.Run(Binary(dir, "tool"), [], TimeSpan.FromMinutes(1)).Stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Bin_names_the_program()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"))), ("src/main.lyr", Says("app")), ("src/tool.lyr", Says("tool")));
        var (exit, _, error) = Run("build", "-C", dir, "--bin", "tool");
        Assert.True(exit == 0, error);
        Assert.True(File.Exists(Binary(dir, "tool")));
        Assert.False(File.Exists(Binary(dir, "app")));

        var (unknown, _, why) = Run("build", "-C", dir, "--bin", "tol");
        Assert.Equal(2, unknown);
        Assert.Contains("error[LYR-CLI0003]: no program 'tol' in package 'app': app, tool", why);
    }

    /// <summary><c>run</c> and <c>--emit</c> take <c>src/main.lyr</c>'s program unless <c>--bin</c>
    /// names another.</summary>
    [Fact]
    public void Run_and_emit_take_the_package_s_main_program()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"))), ("src/main.lyr", Says("app")), ("src/tool.lyr", Says("tool")));
        var (exit, output, error) = Run("build", "-C", dir, "--emit", "ir");
        Assert.True(exit == 0, error);
        Assert.Contains("fn app.main.main", output);
        Assert.DoesNotContain("fn app.tool.main", output);
        var (_, tool, _) = Run("build", "-C", dir, "--emit", "ir", "--bin", "tool");
        Assert.Contains("fn app.tool.main", tool);
    }

    /// <summary>Without <c>src/main.lyr</c>, the only program is the one; of several, <c>--bin</c>
    /// names it.</summary>
    [Fact]
    public void Of_several_programs_bin_names_the_one_to_run()
    {
        var one = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"))), ("src/tool.lyr", Says("tool")));
        var (exit, output, error) = Run("build", "-C", one, "--emit", "ir");
        Assert.True(exit == 0, error);
        Assert.Contains("fn app.tool.main", output);

        var two = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"), ("gen", "src/gen.lyr"))),
            ("src/tool.lyr", Says("tool")), ("src/gen.lyr", Says("gen")));
        var (refused, _, why) = Run("run", "-C", two);
        Assert.Equal(2, refused);
        Assert.Contains("error[LYR-CLI0007]: package 'app' has several programs and no src/main.lyr: tool, gen", why);
        Assert.Contains("= help: --bin <name> names the one to run", why);
        Assert.Equal(0, Run("build", "-C", two).Exit);
        Assert.True(File.Exists(Binary(two, "tool")) && File.Exists(Binary(two, "gen")));
    }

    [Fact]
    public void A_program_s_entry_is_a_file()
    {
        var dir = Package(("lyric.toml", AppManifest + Bins(("tool", "src/tool.lyr"))), ("src/main.lyr", Says("app")));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-PKG0002]: [[bin]] 'tool' enters at 'src/tool.lyr', and there is no such file", error);
    }

    [Fact]
    public void Bin_names_a_program_of_a_package_not_of_a_file()
    {
        var dir = Package(("hello.lyr", Says("hello")));
        var (exit, _, error) = Run("build", Path.Combine(dir, "hello.lyr"), "--bin", "hello");
        Assert.Equal(2, exit);
        Assert.Contains("error[LYR-CLI0003]: '--bin' names a program of the package; a file is a program by itself", error);
    }

    /// <summary>The toolchain a package asks for: this one is a 5.0 — a pin above refuses the
    /// program, for whichever package of it asks; a pin it meets builds.</summary>
    [Fact]
    public void A_package_names_the_least_toolchain_that_builds_it()
    {
        var pinned = AppManifest.Replace("version = \"0.1.0\"\n", "version = \"0.1.0\"\ntoolchain = \">=99.1\"\n");
        var dir = Package(("lyric.toml", pinned), ("src/main.lyr", Says("app")));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(2, exit);
        Assert.Contains("error[LYR-PKG0009]: package 'app' needs lyric 99.1.0 or later, and this is lyric ", error);

        var met = Package(("lyric.toml", AppManifest.Replace("version = \"0.1.0\"\n", "version = \"0.1.0\"\ntoolchain = \"5.0\"\n")), ("src/main.lyr", Says("app")));
        Assert.Equal(0, Run("build", "-C", met).Exit);

        var deep = Package(
            ("lyric.toml", AppManifest + "\n[dependencies]\ngeo = { path = \"deps/geo\" }\n"), ("src/main.lyr", Says("app")),
            ("deps/geo/lyric.toml", "[package]\nname = \"geo\"\nversion = \"0.1.0\"\ntoolchain = \"99.0\"\n"),
            ("deps/geo/src/shapes.lyr", "pub fn one(): int {\n    return 1;\n}\n"));
        var (refused, _, why) = Run("build", "-C", deep);
        Assert.Equal(2, refused);
        Assert.Contains("error[LYR-PKG0009]: package 'geo' needs lyric 99.0.0 or later", why);
    }

    /// <summary>A pin of a development build: this toolchain, built here, is no development build
    /// and meets one of its own version; one of a later version refuses, and says where the
    /// development builds are.</summary>
    [Fact]
    public void A_package_names_the_least_development_build()
    {
        var met = Package(("lyric.toml", AppManifest.Replace("version = \"0.1.0\"\n", "version = \"0.1.0\"\ntoolchain = \"5.0.0-dev.20261119\"\n")), ("src/main.lyr", Says("app")));
        Assert.Equal(0, Run("build", "-C", met).Exit);

        var later = Package(("lyric.toml", AppManifest.Replace("version = \"0.1.0\"\n", "version = \"0.1.0\"\ntoolchain = \"99.0.0-dev.20261119\"\n")), ("src/main.lyr", Says("app")));
        var (exit, _, error) = Run("build", "-C", later);
        Assert.Equal(2, exit);
        Assert.Contains("error[LYR-PKG0009]: package 'app' needs lyric 99.0.0-dev.20261119 or later", error);
        Assert.Contains("lyric toolchain install dev installs the newest development build", error);
    }

    [Theory]
    [InlineData("\"~5.1\"")]
    [InlineData("\"5\"")]
    [InlineData("\"<6.0\"")]
    [InlineData("51")]
    [InlineData("\"5.0-dev.20261119\"")]
    [InlineData("\"5.0.0-dev\"")]
    [InlineData("\"5.0.0-rc.1\"")]
    [InlineData("\"5.0.0-dev.2026111\"")]
    public void A_toolchain_pin_is_a_least_version(string pin)
    {
        var dir = Package(("lyric.toml", AppManifest.Replace("version = \"0.1.0\"\n", $"version = \"0.1.0\"\ntoolchain = {pin}\n")));
        var e = Assert.Throws<ManifestException>(() => Manifest.Read(Path.Combine(dir, "lyric.toml")));
        Assert.Equal("LYR-PKG0002", e.Code);
        Assert.Contains("is no toolchain requirement: \"5.1\" or \">=5.1\"", e.Message);
    }

    /// <summary><c>check</c> of a package with programs checks its library too — every module
    /// under <c>src/</c> —, and says a finding the programs share once.</summary>
    [Fact]
    public void A_check_checks_the_library_beside_the_programs()
    {
        var broken = Package(("lyric.toml", AppManifest), ("src/main.lyr", Says("app")),
            ("src/lib.lyr", "pub fn f(): int {\n    return \"no\";\n}\n"));
        var (exit, _, error) = Run("check", "-C", broken);
        Assert.Equal(1, exit);
        Assert.Contains("lib.lyr", error);
        // '--bin' names one program, checked alone
        Assert.Equal(0, Run("check", "-C", broken, "--bin", "app").Exit);

        var warned = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", "import app { f };\n\nfn main(): int {\n    return f();\n}\n"),
            ("src/lib.lyr", "/// Two.\npub fn f(): int {\n    let unused = 1;\n    return 2;\n}\n"));
        (exit, _, error) = Run("check", "-C", warned);
        Assert.True(exit == 0, error);
        Assert.Single(error.Split('\n'), line => line.Contains("LYR-SEM0071"));
    }

    /// <summary>An error of a module that two programs and the library share is said once.</summary>
    [Fact]
    public void A_check_says_a_shared_error_once()
    {
        var uses = "import app.shared { two };\n\nfn main(): void {\n    let _ = two();\n}\n";
        var dir = Package(("lyric.toml", AppManifest + "\n[[bin]]\nname = \"other\"\nentry = \"src/other.lyr\"\n"),
            ("src/shared.lyr", "/// Two.\npub fn two(): int {\n    return \"no\";\n}\n"),
            ("src/main.lyr", uses), ("src/other.lyr", uses),
            ("src/lib.lyr", "import app.shared { two };\n\n/// Four.\npub fn four(): int {\n    return two() * 2;\n}\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Single(error.Split('\n'), line => line.Contains("error[LYR-"));
    }

    /// <summary>A name only a doc link uses is used: <c>lyric doc</c> follows the link through the
    /// import. An import no code and no link names still is not.</summary>
    [Fact]
    public void A_doc_link_uses_its_import()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/parts.lyr", "/// A.\npub struct Gear {}\n\n/// B.\npub struct Wheel {}\n\n/// C.\npub struct Axle {}\n"),
            ("src/tools.lyr", "/// D.\npub fn turn(): void {}\n"),
            ("src/main.lyr", "//! Turns with [tools.turn].\n\nimport app.parts { Gear, Wheel, Axle };\nimport app.tools;\n\n"
                + "/// Drives a [Gear] and its [Wheel].\nfn main(): void {\n}\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Contains("import 'Axle' is never used", error);
        Assert.Single(error.Split('\n'), line => line.Contains("LYR-SEM0072"));
    }
}
