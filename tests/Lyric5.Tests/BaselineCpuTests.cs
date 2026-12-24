using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What zig builds runs on every machine of its target: a build for this machine asks for the
/// architecture's baseline CPU, where zig would otherwise take the CPU it runs on.
/// </summary>
[Collection("console")]
public class BaselineCpuTests
{
    private static CCompiler Zig() =>
        CCompiler.Locate(CCompilerKind.Zig) ?? throw new InvalidOperationException("zig is required");

    private static bool NamesTheCpu(string command) =>
        command.Contains(" " + CBuild.BaselineCpu + " ", StringComparison.Ordinal)
        || command.Contains(" -target ", StringComparison.Ordinal);

    [Fact]
    public void Every_compile_and_link_of_a_build_for_this_machine_names_the_CPU()
    {
        if (CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n}\n"));
        foreach (var profile in new[] { "debug", "release" })
        {
            var (exit, _, error) = Run("build", "-C", dir, "--profile", profile, "-v", "--color", "never");
            Assert.True(exit == 0, error);
            var commands = error.Split('\n')
                .Where(l => l.StartsWith("running: ", StringComparison.Ordinal) && l.Contains(" cc ", StringComparison.Ordinal))
                .ToList();
            Assert.Contains(commands, c => c.Contains(" -c ", StringComparison.Ordinal));
            Assert.Contains(commands, c => !c.Contains(" -c ", StringComparison.Ordinal));
            Assert.All(commands, c => Assert.True(NamesTheCpu(c), c));
        }
    }

    [Fact]
    public void A_unit_for_this_machine_is_compiled_without_the_CPUs_extensions()
    {
        var dir = TestDirectories.Fresh("lyric5-baseline-");
        var src = Path.Combine(dir, "cpu.c");
        // what zig defines for a CPU beyond the x86-64 baseline; another architecture defines neither
        File.WriteAllText(src,
            "#if defined(__AVX__) || defined(__BMI__)\n#error built for more than the baseline\n#endif\n"
            + "int f(void) { return 1; }\n");
        var build = new CBuild(Zig(), Target.Host, Profile.Release, Path.Combine(dir, "cache"));
        Assert.True(File.Exists(build.CompileOne(new CUnit(src, [], []))));
    }

    [Fact]
    public void An_object_built_with_another_driver_line_is_not_answered()
    {
        var dir = TestDirectories.Fresh("lyric5-driver-key-");
        var src = Path.Combine(dir, "a.c");
        File.WriteAllText(src, "int f(void) { return 1; }\n");
        var unit = new CUnit(src, [], []);
        var zig = new CCompiler(CCompilerKind.Zig, "/usr/bin/zig", "0.16.0");
        var cache = Path.Combine(dir, "cache");
        var here = new CBuild(zig, Target.Host, Profile.Debug, cache).CacheKey(unit);
        var named = new CBuild(zig, Target.Host, Profile.Debug, cache, portable: true).CacheKey(unit);
        Assert.NotEqual(here, named);
    }
}
