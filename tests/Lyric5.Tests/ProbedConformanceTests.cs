using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The unasked <c>Debug</c> is tried type by type and taken back where its body does not check. A
/// conformance proven through one that is taken back later — the holder tried before the type it
/// holds — must not stand: the lowering builds every conformance on record.
/// </summary>
[Collection("console")]
public class ProbedConformanceTests
{
    private const string Job = "    pub var job: fn() -> void = () => { },\n";
    private const string Plain = "    pub var n: int = 0,\n";

    /// <summary>The package <c>app</c> with a <c>Holder</c> of one field, and <c>Work</c> below the
    /// holder in the same file, in another module, or in the package <c>lib</c>.</summary>
    private static string App(string field, string init, string work, string member, string tail = "")
    {
        var declared = "pub class Work {\n" + member + "}\n";
        var import = work switch { "module" => "import self.work { Work };\n", "package" => "import lib { Work };\n", _ => "" };
        var main = "import std.collections { List };\nimport std.sync { Mutex };\n" + import
            + "\nclass Holder {\n    var items: " + field + " = " + init + ",\n}\n\n"
            + (work == "file" ? declared + "\n" : "")
            + "fn main(): void {\n    let h = Holder { };\n" + tail + "}\n";
        var manifest = AppManifest + (work == "package" ? "\n[dependencies]\nlib = { path = \"../lib\" }\n" : "");
        List<(string, string)> files = [("app/lyric.toml", manifest), ("app/src/main.lyr", main)];
        if (work == "module") files.Add(("app/src/work.lyr", declared));
        if (work == "package")
        {
            files.Add(("lib/lyric.toml", "[package]\nname = \"lib\"\nversion = \"0.1.0\"\n"));
            files.Add(("lib/src/lib.lyr", declared));
        }
        return Path.Combine(Package([.. files]), "app");
    }

    [Theory]
    [InlineData("?List<?Work>", "null", "module", true)]
    [InlineData("?List<?Work>", "null", "package", true)]
    [InlineData("?List<?Work>", "null", "file", true)]
    [InlineData("List<?Work>[]", "[]", "file", true)]
    [InlineData("Mutex<List<?Work>>", "Mutex<List<?Work>>.new(List<?Work>.new())", "module", true)]
    [InlineData("?Mutex<List<?Work>>", "null", "package", true)]
    [InlineData("?Mutex<List<?Work>>", "null", "file", true)]
    [InlineData("?Mutex<List<Work>>", "null", "package", true)]
    [InlineData("?Mutex<?Work>", "null", "package", true)]
    [InlineData("?List<Work>", "null", "module", true)]
    [InlineData("?List<?Work>", "null", "package", false)]
    public void A_holder_of_a_type_without_debug_builds(string field, string init, string work, bool function)
    {
        var (exit, _, error) = Run("build", "-C", App(field, init, work, function ? Job : Plain));
        Assert.True(exit == 0, error);
    }

    /// <summary>The records that still hold stay: a list of optionals whose element writes its
    /// <c>Debug</c> in another module renders, beside a type whose own was taken back.</summary>
    [Fact]
    public void A_conformance_that_still_holds_keeps_its_row()
    {
        var root = Package(("lyric.toml", AppManifest),
            ("src/tag.lyr", """
                pub class Tag {
                    pub var n: int = 0,
                }

                extend Tag :: [Debug] {
                    fn debug(): string {
                        return f"tag {this.n}";
                    }
                }
                """),
            ("src/main.lyr", """
                import std.collections { List };
                import std.io { println };
                import self.tag { Tag };

                class Holder {
                    var items: ?List<?Tag> = null,
                }

                class Work {
                    var job: fn() -> void = () => { },
                }

                class Both {
                    var works: ?List<?Work> = null,
                }

                fn main(): void {
                    let items = List<?Tag>.new();
                    items.push(Tag { n = 1 });
                    items.push(null);
                    println(Holder { items = items }.debug());
                }
                """));
        Assert.Equal("Holder { items = [tag 1, null] }\n", BuildAndRun(root, "app", "build", "-C", root));
    }
}
