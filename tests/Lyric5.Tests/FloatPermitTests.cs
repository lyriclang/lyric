using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Lyric5.Compiler;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>@Float</c> and the profile's <c>fastMath</c>: what an operation may do beside computing as
/// written, and that it ends at the function that says so. A permission permits and requires
/// nothing, so a test that asks for a difference asks it of the release build of the compiler
/// Lyric brings, and runs the same program without the permission beside it.
/// </summary>
[Collection("console")]
public class FloatPermitTests
{
    private static string App(string source, string manifest = "", params (string, string)[] more) =>
        Package([("lyric.toml", AppManifest + manifest), ("src/main.lyr", source), .. more]);

    private static string Run(string dir, params string[] flags)
    {
        var (exit, output, error) = PackageFixture.Run(["build", "-C", dir, "--release", "-j", "2", .. flags]);
        Assert.True(exit == 0, error + output);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", "release", host.Triple, "app" + host.ExecutableSuffix);
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        return ran.Stdout.Replace("\r\n", "\n").Trim();
    }

    private static string C(string source)
    {
        var result = TestCompiler.Lower("floats.lyr", source);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        return CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib));
    }

    private const string Sum = """
        import std.core { blackBox };
        import std.io { println };

        @NoInline
        fn permitted(xs: float32[]): float32 {
            var sum: float32 = 0.0;
            for (i in 0..xs.length()) { sum += xs[i]; }
            return sum;
        }

        @NoInline
        @Float { .exact }
        fn exact(xs: float32[]): float32 {
            var sum: float32 = 0.0;
            for (i in 0..xs.length()) { sum += xs[i]; }
            return sum;
        }

        fn main(): void {
            let xs = (0..4096).map((i) => 0.1f32 * ((blackBox(i) % 97) as float32)).toArray();
            println(f"{permitted(xs) == exact(xs)}");
        }
        """;

    [Fact]
    public void Reassociating_takes_a_sum_in_another_order()
    {
        var with = Sum.Replace("@NoInline\nfn permitted", "@NoInline\n@Float { .reassociate }\nfn permitted");
        Assert.NotEqual(Sum, with);
        Assert.Equal("false", Run(App(with)));
        Assert.Equal("true", Run(App(Sum)));
    }

    [Fact]
    public void Fast_math_permits_the_package_and_exact_takes_a_function_out()
    {
        Assert.Equal("false", Run(App(Sum, "\n[profile.release]\nfastMath = true\n")));
        // the same manifest, and both functions take themselves out
        var both = Sum.Replace("@NoInline\nfn permitted", "@NoInline\n@Float { .exact }\nfn permitted");
        Assert.Equal("true", Run(App(both, "\n[profile.release]\nfastMath = true\n")));
        Assert.Equal("false", Run(App(Sum), "--fast-math"));
    }

    [Fact]
    public void A_reciprocal_is_taken_where_it_is_permitted()
    {
        const string source = """
            import std.core { blackBox };
            import std.io { println };

            // two calls: the C compiler would make one division of the two, the exact one
            @NoInline
            @Float { .reciprocal }
            fn permitted(x: float32): float32 { return x / 3.0; }

            @NoInline
            fn exact(x: float32): float32 { return x / 3.0; }

            fn main(): void {
                var differ = 0;
                for (i in 1..2000) {
                    let x = blackBox(i as float32);
                    if (permitted(x) != exact(x)) { differ += 1; }
                }
                println(f"{differ > 0}");
            }
            """;
        Assert.Equal("true", Run(App(source)));
        Assert.Equal("false", Run(App(source.Replace("@Float { .reciprocal }", ""))));
    }

    /// <summary>Fusing needs an instruction for it: arm64 has one, x86-64 from the level v3.</summary>
    [Fact]
    public void Fusing_rounds_once()
    {
        var x86 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        if (x86 && !(Fma.IsSupported && Avx2.IsSupported && Bmi2.IsSupported)) return;
        string[] flags = x86 ? ["--target-cpu", "x86-64-v3"] : [];
        const string source = """
            import std.core { blackBox };
            import std.io { println };

            @Float { .fuse }
            fn permitted(a: float, b: float, c: float): float { return a * b + c; }

            fn main(): void {
                let tiny = 1.0 / 134217728.0;
                println(f"{permitted(blackBox(1.0 + tiny), blackBox(1.0 - tiny), blackBox(-1.0)) == 0.0}");
            }
            """;
        Assert.Equal("false", Run(App(source), flags));
        Assert.Equal("true", Run(App(source.Replace("@Float { .fuse }\n", "")), flags));
    }

    /// <summary>A value an exact function computed stays that value: <c>3 / (x * 7)</c> became
    /// <c>(3 / 7) / x</c> with the pragmas alone, whether the product came back from a call or out
    /// of memory. Also with the two functions in two C units that link-time optimization joins.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("--lto")]
    public void A_permission_leaves_the_arithmetic_behind_a_value_exact(string flag)
    {
        const string other = """
            pub fn seven(x: float32): float32 { return x * 7.0; }
            """;
        const string source = """
            import std.io { println };
            import app.other { seven };

            @Float { .reassociate, .fuse, .reciprocal }
            fn over(x: float32): float32 { return 3.0 / seven(x); }

            @Float { .reassociate, .fuse, .reciprocal }
            fn stored(x: float32): float32 {
                let kept = [seven(x), x];
                return 3.0 / kept[0];
            }

            @Float { .exact }
            fn want(x: float32): float32 {
                let t = seven(x);
                return 3.0 / t;
            }

            fn main(): void {
                var differ = 0;
                var x: float32 = 0.001;
                for (_ in 0..20000) {
                    if (over(x) != want(x) || stored(x) != want(x)) { differ += 1; }
                    x += 0.001;
                }
                println(f"{differ}");
            }
            """;
        Assert.Equal("0", Run(App(source, "", ("src/other.lyr", other)), flag.Length > 0 ? [flag] : []));
    }

    /// <summary>No permission assumes there is no NaN and no infinity or ignores the sign of a zero,
    /// and what hands a value on keeps every bit.</summary>
    [Fact]
    public void Nan_infinity_and_signed_zero_stay()
    {
        const string source = """
            import std.core { blackBox };
            import std.io { println };

            @Float { .reassociate, .fuse, .reciprocal }
            fn check(a: float, z: float, tiny: float): void {
                let n = a / a;
                let inf = 1.0 / a;
                println(f"{n != n} {n.isNan()} {inf > 1.0e308} {1.0 / (z + z) < 0.0} {tiny + 0.0 > 0.0}");
            }

            fn main(): void {
                check(blackBox(0.0), blackBox(-0.0), blackBox(4.9e-324));
            }
            """;
        Assert.Equal("true true true true true", Run(App(source)));
        var debug = App(source);
        Assert.Equal("true true true true true", BuildAndRun(debug, "app", "build", "-C", debug, "-j", "2").Trim());
    }

    [Fact]
    public void Without_a_permission_the_c_says_nothing_of_it()
    {
        const string source = """
            import std.core { blackBox };
            import std.simd { Vec };

            fn lanes(a: Vec<float32, 4>): float32 { return (a * a + a).sum(); }

            fn main(): int {
                return lanes(Vec.splat(blackBox(1.0f32))) as int;
            }
            """;
        var without = C(source);
        Assert.DoesNotContain("LYR_F", without.Replace("LYR_FLOAT", ""));

        var with = C(source.Replace("fn lanes", "@Float { .reassociate }\nfn lanes"));
        // std.simd's operations are the arithmetic of who wrote them
        Assert.Contains("{ LYR_FP_REASSOCIATE ", with);
        Assert.Matches(@"LYR_FP_REASSOCIATE [^}]*LYR_VEC_(ADD|MUL|SUM)_F", with);
    }

    /// <summary><c>fastMath</c> is the package's own: a dependency and std compute as their authors
    /// wrote them.</summary>
    [Fact]
    public void Fast_math_does_not_reach_a_dependency()
    {
        var dir = Package(
            ("lib/lyric.toml", "[package]\nname = \"lib\"\nversion = \"0.1.0\"\n"),
            ("lib/src/lib.lyr", "pub fn theirs(a: float, b: float): float { return a * b; }\n"),
            ("app/lyric.toml", AppManifest + "\n[dependencies]\nlib = { path = \"../lib\" }\n"),
            ("app/src/main.lyr", """
                import std.core { blackBox };
                import lib { theirs };

                fn mine(a: float, b: float): float { return a + b; }

                fn main(): int { return (mine(blackBox(1.0), 2.0) + theirs(blackBox(1.0), 2.0)) as int; }
                """));
        var (exit, output, error) = PackageFixture.Run("build", "-C", Path.Combine(dir, "app"), "--fast-math", "--emit", "c");
        Assert.True(exit == 0, error);
        var permitted = output.Split('\n').Where(l => l.Contains("{ LYR_FP_")).ToList();
        Assert.NotEmpty(permitted);
        Assert.All(permitted, l => Assert.DoesNotContain(" * ", l));
    }

    [Theory]
    [InlineData("@Float { .exact, .fuse }\nfn f(x: float): float { return x; }")]
    [InlineData("@Float { .fast }\nfn f(x: float): float { return x; }")]
    [InlineData("@Float { .fuse, .fuse }\nfn f(x: float): float { return x; }")]
    [InlineData("@Float\nfn f(x: float): float { return x; }")]
    [InlineData("@Float { .fuse }\nstruct S { x: int }")]
    [InlineData("@Inline { .fuse }\nfn f(x: float): float { return x; }\nstruct Inline :: [OnFunction] { }")]
    public void Written_wrong_it_is_refused(string declaration)
    {
        var result = TestCompiler.Lower("floats.lyr", declaration + "\nfn main(): void { }\n");
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.Contains("LYR-SEM0246", rendered.ToString());
    }

    [Theory]
    [InlineData("@Float { .fuse }", true)]
    [InlineData("@Float { .fuse, .reassociate }", false)]
    [InlineData("@Float { .reciprocal }", false)]
    public void A_fused_chain_is_warned_about(string attribute, bool warns)
    {
        var result = TestCompiler.Lower("floats.lyr", attribute + """

            fn dot(a: float[], b: float[]): float {
                var sum = 0.0;
                for (i in 0..a.length()) { sum += a[i] * b[i]; }
                return sum;
            }

            fn main(): void { let _ = dot([1.0], [2.0]); }
            """);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.Equal(warns, rendered.ToString().Contains("LYR-SEM0247"));
    }

    /// <summary>gcc computes exactly, which a permission allows, and the build says so once.</summary>
    [Fact]
    public void Gcc_says_once_that_it_computes_exactly()
    {
        if (Lyric5.Toolchain.CCompiler.Locate(Lyric5.Toolchain.CCompilerKind.Gcc) is null) return;
        var dir = App("""
            @Float { .reassociate }
            fn one(a: float): float { return a + 1.0; }

            @Float { .fuse }
            fn two(a: float): float { return a * a + 1.0; }

            fn main(): void { let _ = one(1.0) + two(1.0); }
            """);
        var (exit, output, error) = PackageFixture.Run("build", "-C", dir, "--cc", "gcc", "-j", "2");
        Assert.True(exit == 0, error + output);
        Assert.Equal(1, error.Split("gcc computes every float operation exactly").Length - 1);
    }

    /// <summary>The same bits with and without <c>fastMath</c> from a dependency and from std, and
    /// other bits from the same loop in the package itself.</summary>
    [Fact]
    public void Fast_math_changes_no_bit_of_std_or_a_dependency()
    {
        const string theirs = """
            pub fn theirs(xs: float32[]): float32 {
                var sum: float32 = 0.0;
                for (i in 0..xs.length()) { sum += xs[i] * xs[i]; }
                return sum;
            }
            """;
        const string app = """
            import std.core { blackBox };
            import std.io { println };
            import lib { theirs };

            @NoInline
            fn mine(xs: float32[]): float32 {
                var sum: float32 = 0.0;
                for (i in 0..xs.length()) { sum += xs[i] * xs[i]; }
                return sum;
            }

            fn main(): void {
                let xs = (0..4096).map((i) => 0.1f32 * ((blackBox(i) % 97) as float32)).toArray();
                println(f"{theirs(xs)} {xs.iter().sum()}");
                println(f"{mine(xs)}");
            }
            """;
        string[] Ran(params string[] flags)
        {
            var dir = Package(
                ("lib/lyric.toml", "[package]\nname = \"lib\"\nversion = \"0.1.0\"\n"),
                ("lib/src/lib.lyr", theirs),
                ("app/lyric.toml", AppManifest + "\n[dependencies]\nlib = { path = \"../lib\" }\n"),
                ("app/src/main.lyr", app));
            return Run(Path.Combine(dir, "app"), flags).Split('\n');
        }

        var exact = Ran();
        var fast = Ran("--fast-math");
        Assert.Equal(exact[0], fast[0]);
        Assert.NotEqual(exact[1], fast[1]);
    }

    [Fact]
    public void The_formatter_keeps_the_list()
    {
        var sm = new Lyric.Core.SourceManager();
        var id = sm.AddVirtual("floats.lyr", "@Float{.reassociate,.fuse}\nfn f(x: float): float {\n    return x;\n}\n");
        var formatted = Lyric.Formatting.Formatter.Format(sm, id, new Lyric.Core.DiagnosticEngine(sm));
        Assert.StartsWith("@Float { .reassociate, .fuse }\n", formatted);
    }

    /// <summary>A function of std.simd that computes with vectors itself is no operation of its
    /// caller's: it computes as it permits. std has none yet, so a copy of std gets one.</summary>
    [Fact]
    public void A_function_of_std_computes_as_it_permits_itself()
    {
        var std = TestDirectories.Fresh("lyric5-std-");
        foreach (var file in Directory.GetFiles(TestCompiler.Stdlib, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(std, Path.GetRelativePath(TestCompiler.Stdlib, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        File.AppendAllText(Path.Combine(std, "std", "simd.lyr"), """

            pub inline fn careful(a: Vec<float32, 4>): Vec<float32, 4> {
                return Vec<float32, 4> { lanes = vmul<float32, 4>(a.lanes, a.lanes) };
            }
            """);

        var result = TestCompiler.Lower("floats.lyr", """
            import std.core { blackBox };
            import std.simd { Vec, careful };

            @Float { .reassociate }
            fn lanes(a: Vec<float32, 4>): float32 { return (careful(a) - a).sum(); }

            fn main(): int { return lanes(Vec.splat(blackBox(1.0f32))) as int; }
            """, std);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        var c = CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, std));

        // its multiplication stays as written; the caller's own operations do not
        Assert.Contains("LYR_VEC_MUL_F", c);
        Assert.DoesNotMatch(@"LYR_FP_REASSOCIATE [^}]*LYR_VEC_MUL_F", c);
        Assert.Matches(@"LYR_FP_REASSOCIATE [^}]*LYR_VEC_SUB_F", c);
        Assert.Matches(@"LYR_FP_REASSOCIATE [^}]*LYR_VEC_SUM_F", c);
    }

    /// <summary>A lambda's arithmetic is the function's it is written in.</summary>
    [Fact]
    public void A_lambda_has_its_functions_permissions()
    {
        const string source = """
            import std.core { blackBox };
            @Float { .reassociate }
            fn later(k: float): fn() -> float {
                return () => k + 0.2;
            }

            fn main(): int { return later(blackBox(1.0))() as int; }
            """;
        Assert.Contains("{ LYR_FP_REASSOCIATE ", C(source));
    }

    /// <summary>A macro that gives a function back keeps what it permits.</summary>
    [Fact]
    public void A_macro_keeps_the_permissions()
    {
        var dir = App("""
            import std.core { blackBox };
            import app.m { Same };

            @Same
            @Float { .reassociate }
            fn add(a: float, b: float): float { return a + b; }

            fn main(): int { return add(blackBox(1.0), 2.0) as int; }
            """, "", ("src/m.lyr", """
            import std.syntax { Decl, FnDecl };

            pub macro Same(target: FnDecl): Decl {
                return Decl.Fn(target);
            }
            """));
        var (exit, output, error) = PackageFixture.Run("build", "-C", dir, "--emit", "c");
        Assert.True(exit == 0, error);
        Assert.Contains("{ LYR_FP_REASSOCIATE ", output);
    }
}
