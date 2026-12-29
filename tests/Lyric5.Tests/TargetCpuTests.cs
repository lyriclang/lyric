using System.Runtime.Intrinsics.X86;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>targetCpu</c>: the CPU a build may assume. The baseline unless the profile or
/// <c>--target-cpu</c> names another; what was built for one is never answered for another; and a
/// program on a machine that lacks what it was built for says so before it runs.
/// </summary>
[Collection("console")]
public class TargetCpuTests
{
    private const string App = "fn main(): void {\n    println(\"ran\");\n}\n";

    private static string AppPackage(string extraManifest = "") =>
        Package(("lyric.toml", AppManifest + extraManifest), ("src/main.lyr", "import std.io { println };\n\n" + App));

    private static bool X86Host => X86Base.IsSupported;

    private static int HostLevel =>
        !Popcnt.IsSupported || !Sse42.IsSupported ? 1
        : !Avx2.IsSupported || !Bmi2.IsSupported || !Fma.IsSupported ? 2
        : !Avx512F.IsSupported || !Avx512BW.IsSupported || !Avx512F.VL.IsSupported ? 3
        : 4;

    /// <summary>A level of x86-64 this machine's CPU lacks, <c>null</c> where it has them all.</summary>
    private static string? Beyond => X86Host && HostLevel is 2 or 3 ? $"x86-64-v{HostLevel + 1}" : null;

    private static List<string> CompilerCommands(string error) => error.Split('\n')
        .Where(l => l.StartsWith("running: ", StringComparison.Ordinal) && l.Contains(" cc ", StringComparison.Ordinal))
        .ToList();

    private static (int Exit, string Out, string Error) Built(string dir, string profile = "debug")
    {
        var host = Target.Host;
        var ran = ProcessRunner.Run(Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
        return (ran.ExitCode, ran.Stdout, ran.Stderr);
    }

    /// <summary>Every unit of the program is compiled for the named CPU; the link stays at the
    /// baseline, and so does the unit that asks the CPU what it has.</summary>
    private static void AssertBuiltFor(string error, string mcpu)
    {
        var commands = CompilerCommands(error);
        var compiles = commands.Where(c => c.Contains(" -c ", StringComparison.Ordinal)).ToList();
        var check = Assert.Single(compiles, c => c.Contains("cpu-check-", StringComparison.Ordinal));
        Assert.Contains(CBuild.BaselineCpu + " ", check);
        Assert.Contains(compiles, c => c != check);
        Assert.All(compiles.Where(c => c != check), c => Assert.Contains(mcpu + " ", c));
        var links = commands.Where(c => !c.Contains(" -c ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(links);
        Assert.All(links, c => Assert.Contains(CBuild.BaselineCpu + " ", c));
    }

    [Fact]
    public void The_flag_names_the_CPU_on_every_unit()
    {
        if (!X86Host || HostLevel < 2 || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = AppPackage();
        var (exit, _, error) = Run("build", "-C", dir, "--target-cpu", "x86-64-v2", "-v", "--color", "never");
        Assert.True(exit == 0, error);
        AssertBuiltFor(error, "-mcpu=x86_64_v2");
    }

    [Fact]
    public void A_profile_of_the_manifest_names_it_and_the_flag_wins()
    {
        if (!X86Host || HostLevel < 2 || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = AppPackage("\n[profile.debug]\ntargetCpu = \"x86-64-v2\"\n");
        var (exit, _, error) = Run("build", "-C", dir, "-v", "--color", "never");
        Assert.True(exit == 0, error);
        AssertBuiltFor(error, "-mcpu=x86_64_v2");
        Assert.Contains("cpu x86-64-v2]", error);

        (exit, _, error) = Run("build", "-C", dir, "--target-cpu", "baseline", "-v", "--color", "never");
        Assert.True(exit == 0, error);
        Assert.DoesNotContain(CompilerCommands(error), c => c.Contains("x86_64_v2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("x86-64-v5")]
    [InlineData("x86_64_v3")]
    [InlineData("haswell")]
    public void A_value_there_is_none_of_is_refused_with_the_ones_there_are(string value)
    {
        var (exit, _, error) = Run("build", "-C", AppPackage(), "--target-cpu", value, "--color", "never");
        Assert.Equal(2, exit);
        Assert.Contains("baseline, x86-64-v2, x86-64-v3, x86-64-v4 or native", error);

        (exit, _, error) = Run("build", "-C", AppPackage($"\n[profile.release]\ntargetCpu = \"{value}\"\n"), "--color", "never");
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-PKG0002", error);
        Assert.Contains("\"baseline\", \"x86-64-v2\"", error);
    }

    [Theory]
    [InlineData("x86-64-v3", "aarch64-linux-gnu")]
    [InlineData("native", "aarch64-linux-gnu")]
    public void A_CPU_the_target_cannot_have_is_refused(string cpu, string target)
    {
        // 'native' is refused for a target other than this machine's, which an AArch64 runner's own is
        if (cpu == "native" && target == Target.Host.Triple) target = "x86_64-linux-gnu";
        foreach (var verb in new[] { "build", "check" })
        {
            var (exit, _, error) = Run(verb, "-C", AppPackage(), "--target-cpu", cpu, "--target", target, "--color", "never");
            Assert.Equal(2, exit);
            Assert.Contains(cpu, error);
            Assert.Contains("baseline", error);
        }
    }

    [Fact]
    public void A_build_for_one_CPU_is_not_answered_for_another()
    {
        if (!X86Host || HostLevel < 3 || CCompiler.Locate() is not { Kind: CCompilerKind.Zig } zig) return;
        var dir = TestDirectories.Fresh("lyric5-cpu-");
        var source = Path.Combine(dir, "avx.c");
        File.WriteAllText(source, "#ifdef __AVX2__\nint built_for_avx2 = 1;\n#else\nint built_for_avx2 = 0;\n#endif\n");
        var cache = Path.Combine(dir, "cache");
        var unit = new CUnit(source, [], []);
        CBuild For(string cpu) => new(zig, Target.Host, BuildProfile.Of(Profile.Release) with { TargetCpu = cpu }, cache);

        var baseline = For("baseline").CompileOne(unit);
        var v3 = For("x86-64-v3").CompileOne(unit);
        var native = For("native").CompileOne(unit);
        Assert.Equal(3, new[] { baseline, v3, native }.Distinct().Count());
        Assert.Equal(baseline, For("baseline").CompileOne(unit));
        Assert.Equal(v3, For("x86-64-v3").CompileOne(unit));
        // 'native' is keyed by what this machine's CPU is, not by the word alone
        Assert.Contains("-mcpu=native:", For("native").CpuKey);
    }

    [Fact]
    public void A_program_built_for_more_than_this_CPU_has_says_so()
    {
        // this machine must lack what is built for: a CPU without AVX-512 runs the v4 build
        if (Beyond is not { } beyond || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = AppPackage();
        var (exit, _, error) = Run("build", "-C", dir, "--target-cpu", beyond, "--color", "never");
        Assert.True(exit == 0, error);
        var ran = Built(dir);
        Assert.Equal(101, ran.Exit);
        Assert.Contains($"{beyond} (targetCpu), which this CPU does not have", ran.Error);
        Assert.Contains("--target-cpu baseline", ran.Error);
        Assert.DoesNotContain("ran", ran.Out);
    }

    /// <summary>The package's C is compiled for the CPU too: the question comes before a
    /// constructor of it, which would run what the CPU lacks.</summary>
    [Fact]
    public void The_CPU_is_asked_before_a_constructor_of_the_packages_C()
    {
        if (Beyond is not { } beyond || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = Package(("lyric.toml", AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n"),
            ("native/early.c", "#include <stdio.h>\n__attribute__((constructor)) static void early(void) { fputs(\"constructor ran\\n\", stderr); }\n"),
            ("src/main.lyr", "fn main(): void {\n}\n"));
        // the control: the constructor is linked, and runs where the CPU has what is asked
        var (exit, _, error) = Run("build", "-C", dir, "--color", "never");
        Assert.True(exit == 0, error);
        Assert.Contains("constructor ran", Built(dir).Error);

        (exit, _, error) = Run("build", "-C", dir, "--target-cpu", beyond, "--color", "never");
        Assert.True(exit == 0, error);
        var ran = Built(dir);
        Assert.Equal(101, ran.Exit);
        Assert.Contains("which this CPU does not have", ran.Error);
        Assert.DoesNotContain("constructor ran", ran.Error);
    }

    [Fact]
    public void The_manifest_does_not_name_native_and_says_the_flag()
    {
        var (exit, _, error) = Run("build", "-C", AppPackage("\n[profile.release]\ntargetCpu = \"native\"\n"), "--color", "never");
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-PKG0002", error);
        Assert.Contains("--target-cpu native", error);
    }

    [Fact]
    public void A_program_built_for_what_this_CPU_has_runs()
    {
        if (!X86Host || HostLevel < 3 || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = AppPackage();
        var (exit, _, error) = Run("build", "-C", dir, "--release", "--target-cpu", "x86-64-v3", "--color", "never");
        Assert.True(exit == 0, error);
        var ran = Built(dir, "release");
        Assert.True(ran.Exit == 0, ran.Error);
        Assert.Contains("ran", ran.Out);
    }

    /// <summary>The C a build script compiles with the toolchain's compiler is for the same CPU.</summary>
    [Fact]
    public void A_build_scripts_compiler_is_told_the_CPU()
    {
        if (!X86Host || HostLevel < 2 || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = Package(("lyric.toml", AppManifest), ("build.lyr", "fn main(): void {\n}\n"), ("src/main.lyr", "fn main(): void {\n}\n"));
        var wrapper = Path.Combine(dir, "out", "build-script", OperatingSystem.IsWindows() ? "cc.cmd" : "cc");

        var (exit, _, error) = Run("build", "-C", dir, "--target-cpu", "x86-64-v2");
        Assert.True(exit == 0, error);
        Assert.Contains(" -mcpu=x86_64_v2 ", File.ReadAllText(wrapper));

        // back to the baseline: the script runs again, with the compiler of that build
        (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Contains(" -mcpu=baseline ", File.ReadAllText(wrapper));
    }

    [Fact]
    public void Doctor_says_the_level_of_this_CPU()
    {
        var (_, output, _) = Run("doctor", "--color", "never");
        var line = output.Split('\n').Single(l => l.Contains(" cpu ", StringComparison.Ordinal));
        if (X86Host) Assert.Contains(HostLevel == 1 ? "x86-64" : $"x86-64-v{HostLevel}", line);
    }
}
