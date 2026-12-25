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

    private const string Printer = "class Printer<T :: [Debug]> {\n    var item: ?T = null,\n}\n";
    private const string Show = "fn show<T :: [Debug]>(x: T): string {\n    return x.debug();\n}\n";

    /// <summary>A bound that held only while the type's unasked <c>Debug</c> was still to be tried
    /// is refused, whichever of the two stands first: a field, a binding, a literal and an alias of
    /// <c>Printer&lt;?Work&gt;</c>, and a generic call in a module's initializer (lyric#955).</summary>
    [Theory]
    [InlineData("class Holder {\n    var printer: ?Printer<?Work> = null,\n}\n", "Holder { }", false)]
    [InlineData("class Holder {\n    var printer: ?Printer<?Work> = null,\n}\n", "Holder { }", true)]
    [InlineData("let held: ?Printer<?Work> = null;\n", "held", false)]
    [InlineData("let held: ?Printer<?Work> = null;\n", "held", true)]
    [InlineData("let held = Printer<?Work> { };\n", "held", false)]
    [InlineData("let held = Printer<?Work> { };\n", "held", true)]
    [InlineData("type Held = ?Printer<?Work>;\n\nclass Holder {\n    var printer: Held = null,\n}\n", "Holder { }", false)]
    [InlineData("let held = show<Work>(Work { });\n", "held", false)]
    [InlineData("let held = show<Work>(Work { });\n", "held", true)]
    [InlineData("let held = show(Work { });\n", "held", false)]
    public void A_bound_on_a_type_without_debug_is_refused_once(string use, string value, bool workFirst)
    {
        var work = "class Work {\n" + Job.Replace("pub ", "") + "}\n";
        var main = Printer + Show + (workFirst ? work : "") + use + (workFirst ? "" : work)
            + "fn main(): void {\n    let _ = " + value + ";\n}\n";
        var (exit, output, error) = Run("build", "-C", Package(("lyric.toml", AppManifest), ("src/main.lyr", main)));
        Assert.True(exit == 1, output + error);
        Assert.Equal(1, error.Split("error[").Length - 1);
        Assert.Contains("error[LYR-SEM0028]", error);
    }

    /// <summary>The same where the holder stands in a module that is tried before the type's.</summary>
    [Fact]
    public void A_bound_on_a_type_of_another_module_is_refused_once()
    {
        var root = Package(("lyric.toml", AppManifest),
            ("src/work.lyr", "pub class Work {\n" + Job + "}\n"),
            ("src/holder.lyr", "import self.work { Work };\n\n" + Printer
                + "pub class Holder {\n    var printer: ?Printer<?Work> = null,\n}\n"),
            ("src/main.lyr", "import self.holder { Holder };\n\nfn main(): void {\n    let _ = Holder { };\n}\n"));
        var (exit, output, error) = Run("build", "-C", root);
        Assert.True(exit == 1, output + error);
        Assert.Equal(1, error.Split("error[").Length - 1);
        Assert.Contains("error[LYR-SEM0028]", error);
    }

    private const string NoMember = "error[LYR-SEM0012]: 'Work' has no member 'debug'";
    private const string NoCast = "error[LYR-SEM0001]: cannot assign 'Work' to 'Debug'";

    /// <summary>A module's initializer is refused what a function's body is refused: the unasked
    /// <c>Debug</c> that is taken back gives it no member and no conformance, whichever of the two
    /// stands first.</summary>
    [Theory]
    [InlineData("let held = Work { }.debug();\n", "held", NoMember, false)]
    [InlineData("let held = Work { }.debug();\n", "held", NoMember, true)]
    [InlineData("let held = Work { }.debug;\n", "held", NoMember, false)]
    [InlineData("class Holder {\n    static let text = Work { }.debug();\n}\n", "Holder.text", NoMember, false)]
    [InlineData("let held: Debug = Work { };\n", "held", NoCast, false)]
    [InlineData("let held: Debug = Work { };\n", "held", NoCast, true)]
    [InlineData("let held: Debug[] = [Work { }];\n", "held", NoCast, false)]
    public void A_debug_that_is_taken_back_is_refused_in_an_initializer(string use, string value, string refusal,
        bool workFirst)
    {
        var work = "class Work {\n" + Job.Replace("pub ", "") + "}\n";
        var main = (workFirst ? work : "") + use + (workFirst ? "" : work)
            + "fn main(): void {\n    let _ = " + value + ";\n}\n";
        var (exit, output, error) = Run("build", "-C", Package(("lyric.toml", AppManifest), ("src/main.lyr", main)));
        Assert.True(exit == 1, output + error);
        Assert.Equal(1, error.Split("error[").Length - 1);
        Assert.Contains(refusal, error);
    }

    /// <summary>The same where the initializer stands in another module than the type.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_debug_of_another_module_that_is_taken_back_is_refused(bool initializerInMain)
    {
        const string binding = "import self.work { Work };\n\npub let held = Work { }.debug();\n";
        var main = (initializerInMain ? binding : "import self.holder { held };\n")
            + "\nfn main(): void {\n    let _ = held;\n}\n";
        List<(string, string)> files = [("lyric.toml", AppManifest), ("src/work.lyr", "pub class Work {\n" + Job + "}\n"),
            ("src/main.lyr", main)];
        if (!initializerInMain) files.Add(("src/holder.lyr", binding));
        var (exit, output, error) = Run("build", "-C", Package([.. files]));
        Assert.True(exit == 1, output + error);
        Assert.Equal(1, error.Split("error[").Length - 1);
        Assert.Contains(NoMember, error);
    }

    /// <summary>A <c>Debug</c> that stays is there for an initializer, with the type declared
    /// below it.</summary>
    [Fact]
    public void An_initializer_reaches_a_debug_that_stays()
    {
        var main = """
            import std.io { println };

            class Holder {
                static let text = Work { }.debug();
            }

            let called = Work { }.debug();
            let value = Work { }.debug;
            let cast: Debug = Work { };

            class Work {
                var n: int = 7,
            }

            fn main(): void {
                println(Holder.text);
                println(called);
                println(value());
                println(cast.debug());
            }
            """;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        Assert.Equal(string.Concat(Enumerable.Repeat("Work { n = 7 }\n", 4)), BuildAndRun(root, "app", "build", "-C", root));
    }

    /// <summary>A module's <c>let</c> may take a name the unasked <c>Debug</c> is written with. The
    /// block is tried before that <c>let</c> has a type, and is taken back all the same.</summary>
    [Theory]
    [InlineData("StringBuilder", false)]
    [InlineData("debugArray", false)]
    [InlineData("debugOptional", false)]
    [InlineData("debugSlice", true)]
    public void A_global_that_takes_a_name_of_the_derived_debug_builds(string name, bool imported)
    {
        var main = (imported ? $"import self.names {{ {name} }};\n" : $"let {name} = 5;\n")
            + "import std.io { println };\n\nclass Parts {\n    var a: int[] = [],\n    var o: ?int = null,\n"
            + "    var s: ?Slice<int> = null,\n    var v: Slice<int>,\n}\n\n"
            + $"fn main(): void {{\n    let xs = [1];\n    let _ = Parts {{ v = xs[0..1] }};\n    println(f\"{{{name}}}\");\n}}\n";
        List<(string, string)> files = [("lyric.toml", AppManifest), ("src/main.lyr", main)];
        if (imported) files.Add(("src/names.lyr", $"pub let {name} = 5;\n"));
        var root = Package([.. files]);
        Assert.Equal("5\n", BuildAndRun(root, "app", "build", "-C", root));
    }

    /// <summary>A bound that holds stays said nothing about, at the same places, with the type
    /// declared below them.</summary>
    [Fact]
    public void A_bound_on_a_type_with_debug_builds()
    {
        var main = "import std.io { println };\n\n" + Printer + Show + """
            class Holder {
                var printer: ?Printer<?Work> = null,
            }

            let held: ?Printer<?Work> = null;
            let shown = show<Work>(Work { });

            class Work {
                var n: int = 7,
            }

            fn main(): void {
                let _ = Holder { };
                let _ = held;
                println(shown);
            }
            """;
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        Assert.Equal("Work { n = 7 }\n", BuildAndRun(root, "app", "build", "-C", root));
    }
}
