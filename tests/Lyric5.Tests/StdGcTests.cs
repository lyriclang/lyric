using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>std.gc</c>: the collector's numbers, a collection on demand and the heap's limit,
/// with both collectors.</summary>
[Collection("console")]
public class StdGcTests
{
    public static TheoryData<string, string> Builds => new()
    {
        { "debug", "immix" },
        { "release", "immix" },
        { "debug", "boehm" },
        { "release", "boehm" },
    };

    private static string Program(string source) => Package(("lyric.toml", AppManifest), ("src/main.lyr", source));

    private static (int Exit, string Out, string Err) Run(string source, string profile, string collector)
    {
        var dir = Program(source);
        var (built, _, said) = RunRaw("build", "-C", dir, "--profile", profile, "--gc", collector);
        Assert.True(built == 0, said);
        var program = Directory.GetFiles(Path.Combine(dir, "out", profile), "app" + Target.Host.ExecutableSuffix,
            SearchOption.AllDirectories).Single();
        var result = ProcessRunner.Run(program, [], TimeSpan.FromMinutes(5));
        return (result.ExitCode, result.Stdout.Replace("\r\n", "\n"), result.Stderr);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void The_numbers_count_the_collections_and_fit_together(string profile, string collector)
    {
        var (exit, output, error) = Run("""
            import std.io { println };
            import std.gc;

            fn main(): void {
                let first = gc.stats();
                let again = gc.stats();
                // asking collects nothing
                println(again.collections == first.collections);
                var kept = [""] * 1000;
                for (i in 0..100000) {
                    kept[i % 1000] = f"item {i}";
                }
                gc.collect();
                gc.collect();
                let after = gc.stats();
                println(after.fullCollections >= first.fullCollections + 2);
                println(after.collections == after.youngCollections + after.fullCollections);
                println(after.pauses.total >= after.pauses.max && after.pauses.max >= after.pauses.p99);
                println(after.pauses.p99 >= after.pauses.median && after.pauses.median.nanos() > 0);
                println(after.heapBytes >= after.liveBytes && after.liveBytes > 0);
                println(kept.length());
            }

            """, profile, collector);
        Assert.True(exit == 0, error);
        Assert.Equal("true\ntrue\ntrue\ntrue\ntrue\ntrue\n1000\n", output);
    }

    /// <summary>The call itself does not fail below what the heap already holds; the next memory asked
    /// of the heap does. 0 takes the limit away.</summary>
    [Theory]
    [MemberData(nameof(Builds))]
    public void A_limit_ends_the_program_where_the_heap_would_outgrow_it(string profile, string collector)
    {
        var (exit, output, error) = Run("""
            import std.io { println };
            import std.gc;

            fn grow(rounds: int): int {
                var kept = [[0] * 0] * rounds;
                for (i in 0..rounds) {
                    kept[i] = [i] * 100_000;
                }
                return kept.length();
            }

            fn main(): void {
                println(grow(20));
                gc.setHeapLimit(1024 * 1024);
                println("set below what is held");
                gc.setHeapLimit(0);
                println(grow(40));
                gc.setHeapLimit(48 * 1024 * 1024);
                println("limited");
                println(grow(200));
            }

            """, profile, collector);
        Assert.Equal(101, exit);
        Assert.Equal("20\nset below what is held\n40\nlimited\n", output);
        Assert.Contains("panic [LYR-RT0005]", error);
    }

    [Fact]
    public void A_negative_limit_panics()
    {
        var (exit, _, error) = Run("""
            import std.gc;

            fn main(): void {
                gc.setHeapLimit(-1);
            }

            """, "debug", "immix");
        Assert.Equal(101, exit);
        Assert.Contains("setHeapLimit: the limit cannot be negative", error);
    }
}
