using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;
using Profile = Lyric5.Toolchain.Profile;

namespace Lyric5.Tests;

/// <summary>
/// What a large program's build needs: its C is cut into units by size, and the manifest says how
/// long one compile and the link may take.
/// </summary>
[Collection(nameof(LargeBuild))]
public class LargeBuildTests
{
    [Fact]
    public void Generic_instances_are_cut_into_units_by_size_and_the_program_stays_the_same()
    {
        const int Count = 60;
        var types = string.Concat(Enumerable.Range(0, Count).Select(i => $"struct S{i} {{ v: int }}\n"));
        var calls = string.Concat(Enumerable.Range(0, Count).Select(i => $"    total += held(S{i} {{ v = {i} }}).length();\n"));
        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", $$"""
            import std.io { println };

            {{types}}
            fn held<T>(x: T): T[] {
                return [x, x, x];
            }

            fn main(): void {
                var total = 0;
            {{calls}}
                println(f"{total}");
            }
            """));

        var before = Environment.GetEnvironmentVariable("LYRIC_PART_BUDGET");
        Environment.SetEnvironmentVariable("LYRIC_PART_BUDGET", "40");
        try
        {
            var (exit, _, error) = Run("build", "-C", root, "--color", "never");
            Assert.True(exit == 0, error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LYRIC_PART_BUDGET", before);
        }

        var units = Directory.GetFiles(Path.Combine(root, "out", "cache", "units"), "inst-*.c").Select(File.ReadAllText).ToList();
        Assert.Contains(units, unit => unit.Contains("generic instance 'bucket-", StringComparison.Ordinal)
                                       && unit.Contains(".2 (", StringComparison.Ordinal));
        var exe = Path.Combine(root, "out", "debug", Target.Host.Triple, "app" + Target.Host.ExecutableSuffix);
        var ran = ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal($"{3 * Count}\n", ran.Stdout.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("ccTimeout = 0")]
    [InlineData("ccTimeout = \"600\"")]
    [InlineData("linkTimeout = -1")]
    public void A_time_limit_is_a_positive_number_of_seconds(string line)
    {
        var root = Package(("lyric.toml", AppManifest.Replace("[package]", "[package]\n" + line)),
            ("src/main.lyr", "fn main(): void {}\n"));
        var (exit, _, error) = Run("check", "-C", root, "--color", "never");
        Assert.True(exit != 0, error);
        Assert.Contains("LYR-PKG0002", error);
        Assert.Contains("number of seconds", error);
    }

    [Fact]
    public void A_compile_that_takes_too_long_names_the_setting_that_gives_it_longer()
    {
        var dir = TestDirectories.Fresh("lyric5-limit-");
        var source = Path.Combine(dir, "a.c");
        File.WriteAllText(source, "int a;\n");
        var build = new CBuild(CCompiler.Locate()!, Target.Host, Profile.Debug, Path.Combine(dir, "cache"))
        {
            Limit = TimeSpan.FromMilliseconds(1),
        };
        var stopped = Assert.ThrowsAny<Exception>(() => build.Compile([new CUnit(source, [], [])]));
        Assert.Contains("'ccTimeout' in [package] of lyric.toml", stopped.ToString());
    }
}

[CollectionDefinition(nameof(LargeBuild), DisableParallelization = true)]
public sealed class LargeBuild;
