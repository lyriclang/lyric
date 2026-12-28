using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// The verbs of <c>lyric5</c>, run in-process through <c>Main</c>:
/// what it does not know is exit 2, what the program did wrong is exit 1, and <c>build --emit ir</c>
/// prints the IR of a program the subset gate lets through. The tests share the console, so they
/// run one at a time.
/// </summary>
[Collection("console")]
public class DriverTests
{
    private static readonly string Root = RuntimeLayout.FindRoot(AppContext.BaseDirectory);

    private static (int Exit, string Out, string Err) Run(params string[] args)
    {
        var savedOut = Console.Out;
        var savedErr = Console.Error;
        var output = new StringWriter();
        var error = new StringWriter();
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var exit = Program.Drive(args);
            return (exit, output.ToString().Replace("\r\n", "\n"), error.ToString().Replace("\r\n", "\n"));
        }
        finally
        {
            Console.SetOut(savedOut);
            Console.SetError(savedErr);
        }
    }

    private static string Program_(string name) => Path.Combine(Root, "tests", "Lyric5.Tests", "programs", name);

    [Fact]
    public void An_unknown_verb_is_exit_2()
    {
        var (exit, _, err) = Run("frobnicate");
        Assert.Equal(2, exit);
        Assert.Contains("LYR-CLI0003", err);
    }

    [Fact]
    public void An_unknown_option_is_exit_2()
    {
        var (exit, _, err) = Run("build", Program_("hello.lyr"), "--emit", "ir", "--fast");
        Assert.Equal(2, exit);
        Assert.Contains("'--fast'", err);
    }

    [Fact]
    public void A_missing_file_is_exit_2()
    {
        var (exit, _, err) = Run("build", Program_("nowhere.lyr"), "--emit", "ir");
        Assert.Equal(2, exit);
        Assert.Contains("LYR-CLI0001", err);
    }

    [Fact]
    public void Hello_emits_its_ir()
    {
        var (exit, output, err) = Run("build", Program_("hello.lyr"), "--emit", "ir");
        Assert.True(exit == 0, err);
        // A single file is a package of its own, named after the file.
        Assert.Contains("fn hello.main -> i64", output);
        // println is std.io's, a Lyric function over the console's buffer
        Assert.Contains("call std.io.println<string>(", output);
        Assert.Contains("callimport C:lyr_console_put(", output);
        // An f-string writes into one builder, no chain of concat.
        Assert.Contains("call std.core.fstringEnd(", output);
        Assert.DoesNotContain("std.string.concat", output);
    }

    [Fact]
    public void Fib_emits_its_c()
    {
        var (exit, output, err) = Run("build", Program_("fib.lyr"), "--emit", "c");
        Assert.True(exit == 0, err);
        // Only its own unit names it, so it is static (StaticFunctionTests has the rule).
        Assert.Contains("\nstatic int64_t lyr__fib_fib(int64_t n)", output);
        // The module bindings first — std.core's float constants are every program's.
        Assert.Contains("int main(int argc, char **argv) { return lyr_run_main(argc, argv, lyr_entry); }", output);
        Assert.Contains("return lyr__fib_main(); }", output);
    }

    /// <summary>The program's C is split into an entry unit, one unit per source module, and one
    /// content-addressed unit per generic instance under 'cache/units/'; the list of them is the
    /// build's record, and a second build of the same program compiles nothing.</summary>
    [Fact]
    public void A_build_writes_one_cache_unit_per_generic_instance()
    {
        var (exit, _, err) = Run("build", Program_("generics.lyr"));
        Assert.True(exit == 0, err);

        var project = Project.ForFile(Program_("generics.lyr"));
        var manifest = Directory.EnumerateFiles(project.CacheDir, "generics-*.units")
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
        var units = File.ReadAllLines(manifest).Where(line => line.Length > 0).ToList();
        var names = units.Select(Path.GetFileName).ToList();
        Assert.Equal(1, names.Count(n => n!.StartsWith("entry-", StringComparison.Ordinal)));
        Assert.Equal(3, names.Count(n => n!.StartsWith("mod-", StringComparison.Ordinal)));
        Assert.Equal(8, names.Count(n => n!.StartsWith("inst-", StringComparison.Ordinal)));
        Assert.Equal(12, units.Count);
        Assert.All(units, unit => Assert.True(File.Exists(unit), unit));

        var executable = project.Executable(Profile.Debug, Target.Host);
        var linked = File.GetLastWriteTimeUtc(executable);
        var (again, _, err2) = Run("build", Program_("generics.lyr"));
        Assert.True(again == 0, err2);
        Assert.Equal(linked, File.GetLastWriteTimeUtc(executable));
    }

    [Fact]
    public void Per_module_c_caching_recompiles_only_edited_module()
    {
        var dir = PackageFixture.Package(
            ("lyric.toml", PackageFixture.AppManifest),
            ("src/helper.lyr", """
                pub fn compute(x: int): int {
                    return x * 2 + 1;
                }

                """),
            ("src/main.lyr", """
                import std.io { println };
                import app.helper { compute };

                fn main(): void {
                    println(f"{compute(10)}");
                }

                """));

        var (exit1, _, err1) = Run("build", "-C", dir, "-v", "--color", "never");
        Assert.True(exit1 == 0, err1);
        Assert.Contains("Compiled app (helper)", err1);
        Assert.Contains("Compiled app (main)", err1);

        File.WriteAllText(Path.Combine(dir, "src", "helper.lyr"), """
            pub fn compute(x: int): int {
                return x * 3 + 7;
            }

            """);

        var (exit2, _, err2) = Run("build", "-C", dir, "-v", "--color", "never");
        Assert.True(exit2 == 0, err2);
        var compiledLines = err2.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains("Compiled ", StringComparison.Ordinal))
            .ToList();
        var only = Assert.Single(compiledLines);
        Assert.Contains("app (helper)", only);
        Assert.DoesNotContain("app (main)", err2);
        Assert.DoesNotContain("a generic instance", err2);

        var exe = Path.Combine(dir, "out", "debug", Target.Host.Triple, "app" + Target.Host.ExecutableSuffix);
        var ran = ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal("37\n", ran.Stdout.Replace("\r\n", "\n"));
    }

    /// <summary>A module whose C would outweigh what one run of the C compiler should take is cut
    /// into parts, each a unit of its own — compiled side by side, linked into the same program —,
    /// and a second copy of the package in another directory cuts it into the same parts.</summary>
    [Fact]
    public void A_large_module_is_compiled_in_parts_cut_the_same_everywhere()
    {
        var functions = new System.Text.StringBuilder();
        var calls = new System.Text.StringBuilder();
        const int Count = 1500;
        for (var i = 0; i < Count; i++)
        {
            functions.Append($$"""
                pub fn step{{i}}(x: int): int {
                    var s = x;
                    for (k in 0..3) {
                        if (s % 2 == 0) { s = s / 2 + k; } else { s = s * 3 + {{i}}; }
                        if (s > 100000) { s = s % 1000; }
                    }
                    return s;
                }

                """);
            calls.Append($"    total = total + step{i}({i}) % 7;\n");
        }
        (string, string)[] Files() =>
        [
            ("lyric.toml", PackageFixture.AppManifest),
            ("src/main.lyr", "import std.io { println };\n\n" + functions
                + "fn main(): void {\n    var total = 0;\n" + calls + "    println(f\"{total}\");\n}\n"),
        ];
        var expected = 0L;
        for (var i = 0; i < Count; i++)
        {
            long s = i;
            for (var k = 0; k < 3; k++)
            {
                s = s % 2 == 0 ? s / 2 + k : s * 3 + i;
                if (s > 100000) s %= 1000;
            }
            expected += s % 7;
        }

        List<string> Parts(string dir)
        {
            var (exit, _, err) = Run("build", "-C", dir, "-v", "--color", "never");
            Assert.True(exit == 0, err);
            Assert.Contains("Compiled app (main, part 1 of ", err);
            var exe = Path.Combine(dir, "out", "debug", Target.Host.Triple, "app" + Target.Host.ExecutableSuffix);
            var ran = ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
            Assert.True(ran.ExitCode == 0, ran.Stderr);
            Assert.Equal($"{expected}\n", ran.Stdout.Replace("\r\n", "\n"));
            var manifest = Directory.EnumerateFiles(Path.Combine(dir, "out", "cache"), "app-*.units").Single();
            return File.ReadAllLines(manifest).Where(line => line.Length > 0)
                .Select(line => Path.GetFileName(line)!).Where(name => name.StartsWith("mod-", StringComparison.Ordinal)).ToList();
        }

        var first = Parts(PackageFixture.Package(Files()));
        Assert.True(first.Count >= 2, string.Join(", ", first));
        Assert.Equal(first, Parts(PackageFixture.Package(Files())));
    }

    [Fact]
    public void Hello_emits_its_c()
    {
        var (exit, output, err) = Run("build", Program_("hello.lyr"), "--emit", "c");
        Assert.True(exit == 0, err);
        Assert.Contains("lyr__std_io_println_string_", output);
        // std calls its runtime as any C function: under its symbol, declared, no wrapper
        Assert.Contains("__asm__(LYR_C_SYMBOL(\"lyr_console_put\"))", output);
        Assert.Contains("= lyr_c_lyr_console_put(", output);
        Assert.Contains("LYR_STR_INIT(\"Hello, \")", output);
    }

    [Fact]
    public void A_program_outside_the_core_is_exit_1_with_the_milestone()
    {
        var (exit, output, err) = Run("build", Program_("not_yet.lyr"), "--emit", "ir");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.Contains("LYR-CG0001", err);
        Assert.Contains("a function without a body is the standard library's", err);
    }

    [Fact]
    public void A_program_with_an_error_is_exit_1()
    {
        var (exit, _, err) = Run("build", Program_("broken.lyr"), "--emit", "ir");
        Assert.Equal(1, exit);
        Assert.Contains("error[", err);
        Assert.DoesNotContain("LYR-CG0001", err);
    }

    [Fact]
    public void Version_names_the_edition()
    {
        var (exit, output, _) = Run("version");
        Assert.Equal(0, exit);
        Assert.StartsWith("lyric 5.1.1", output);
        Assert.Contains("edition     5", output);
    }
}
