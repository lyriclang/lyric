using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A counted loop whose body calls nothing runs in blocks of <c>LYR_POLL_EVERY</c> passes in the
/// release profile, the poll between the blocks instead of in every pass, and an array's length is read
/// once before the loop. What it keeps: every result, every check, the place of every panic, and the
/// contract that a stop waits at most a block of passes. Each program runs in both profiles — the debug
/// build has no blocks — and must answer the same; the emitted C says which loops became blocks.
/// Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class StripMiningTests
{
    private static (int Exit, string Out, string Err) Both(string source, out string c)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));
        var debug = RunProgram(dir, "debug");
        c = EmittedC(dir);
        var release = RunProgram(dir, "release");
        Assert.Equal(debug.Exit, release.Exit);
        Assert.Equal(debug.Out, release.Out);
        Assert.Equal(FirstLine(debug.Err), FirstLine(release.Err));
        return release;
    }

    private static string FirstLine(string text) => text.Split('\n')[0];

    private static (int Exit, string Out, string Err) RunProgram(string dir, string profile)
    {
        var (exit, _, error) = Run("build", "--profile", profile, "-C", dir);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix);
        Assert.True(File.Exists(exe), $"no binary {exe}");
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        return (ran.ExitCode, ran.Stdout.Replace("\r\n", "\n"), ran.Stderr.Replace("\r\n", "\n"));
    }

    /// <summary>The C of the release build, in whole.</summary>
    private static string EmittedC(string dir)
    {
        var (exit, output, error) = Run("build", "--profile", "release", "--emit", "c", "-C", dir);
        Assert.True(exit == 0, error);
        return output;
    }

    /// <summary>How many loops of the C poll once per block.</summary>
    private static int Blocks(string c) => System.Text.RegularExpressions.Regex.Matches(c, @"LYR_POLL_BLOCK\(").Count;

    [Fact]
    public void A_loop_without_a_call_runs_in_blocks_and_adds_up_the_same()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn total(xs: int[]): int {
                var s = 0;
                for (i in 0..xs.length()) { s = s + xs[i] % 7; }
                return s;
            }
            fn fill(xs: int[], n: int): void {
                for (i in 0..n) { xs[i] = i * 3; }
            }
            fn main(): void {
                let xs = [0] * 5000;
                fill(xs, 5000);
                println(f"{total(xs)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("14997\n", output);
        Assert.True(Blocks(c) >= 2, "both loops poll per block");
    }

    [Fact]
    public void A_nested_short_loop_runs_in_blocks_and_the_outer_loop_keeps_its_poll()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn run(a: int[], rows: int): int {
                var total = 0;
                for (r in 0..rows) {
                    for (k in 0..8) { total = total + a[k] * (r % 7); }
                }
                return total;
            }
            fn main(): void {
                println(f"{run([1, 2, 3, 4, 5, 6, 7, 8], 3000)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal(1, Blocks(c));
        Assert.Equal("323784\n", output);
    }

    [Fact]
    public void The_edges_of_a_range_are_the_same_as_without_blocks()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn count(lo: int, hi: int): int {
                var n = 0;
                for (i in lo..hi) { n = n + 1; }
                return n;
            }
            fn sumTo(lo: int, hi: int): int {
                var n = 0;
                for (i in lo..hi) { n = n + (i - lo); }
                return n;
            }
            fn main(): void {
                let top = 9223372036854775807;
                let bottom = -9223372036854775807 - 1;
                println(f"{count(5, 5)} {count(7, 3)} {count(0, 1)} {count(0, 1024)} {count(0, 1025)} {count(0, 2048)} {count(0, 3000)}");
                println(f"{count(top - 5, top)} {count(top - 2000, top)} {count(bottom, bottom + 3)} {count(bottom, bottom + 2500)}");
                println(f"{sumTo(0, 5000)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("0 0 1 1024 1025 2048 3000\n5 2000 3 2500\n12497500\n", output);
        Assert.True(Blocks(c) >= 2);
    }

    [Fact]
    public void Break_continue_and_return_leave_the_blocks_as_they_leave_any_loop()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn firstOver(xs: int[], limit: int): int {
                for (i in 0..xs.length()) {
                    if (xs[i] > limit) { return i; }
                }
                return -1;
            }
            fn skipping(n: int): int {
                var s = 0;
                for (i in 0..n) {
                    if (i % 3 == 0) { continue; }
                    if (i > 2500) { break; }
                    s = s + i;
                }
                return s;
            }
            fn main(): void {
                let xs = [0] * 3000;
                for (i in 0..3000) { xs[i] = i; }
                println(f"{firstOver(xs, 1500)} {firstOver(xs, 99999)} {skipping(5000)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("1501 -1 2084167\n", output);
        Assert.True(Blocks(c) >= 2);
    }

    [Fact]
    public void A_wrong_index_panics_at_the_same_place_inside_a_block()
    {
        var (exit, _, error) = Both("""
            import std.io { println };

            fn fill(xs: int[], n: int): void {
                for (i in 0..n) { xs[i] = i; }
            }
            fn main(): void {
                let xs = [0] * 1500;
                fill(xs, 3000);
                println("not reached");
            }
            """, out var c);
        Assert.NotEqual(0, exit);
        Assert.Contains("index 1500 out of bounds for length 1500", error);
        Assert.True(Blocks(c) >= 1);
    }

    [Fact]
    public void A_loop_that_calls_keeps_its_poll_at_every_pass()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn twice(n: int): int { if (n <= 0) { return 0; } return 2 + twice(n - 1); }
            fn called(n: int): int {
                var s = 0;
                for (i in 0..n) { s = s + twice(i) / 2; }
                return s;
            }
            fn made(n: int): int {
                var s = 0;
                for (i in 0..n) { let xs = [i, i]; s = s + xs[1]; }
                return s;
            }
            fn captured(n: int): int {
                var s = 0;
                for (i in 0..n) { let f = () => i; s = s + f(); }
                return s;
            }
            fn main(): void {
                println(f"{called(2000)} {made(2000)} {captured(2000)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("1999000 1999000 1999000\n", output);
        Assert.Equal(0, Blocks(c));
    }

    [Fact]
    public void An_inclusive_range_and_a_loop_in_a_loop_keep_their_poll()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn upTo(n: int): int {
                var s = 0;
                for (i in 0..=n) { s = s + i; }
                return s;
            }
            fn grid(n: int): int {
                var s = 0;
                for (i in 0..n) { for (j in 0..n) { s = s + i * j; } }
                return s;
            }
            fn main(): void {
                println(f"{upTo(3000)} {grid(100)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("4501500 24502500\n", output);
        // the inner loop of the grid runs in blocks; the inclusive loop and the outer one do not
        Assert.Equal(1, Blocks(c));
    }

    [Fact]
    public void A_reassigned_array_is_read_again_and_its_length_is_the_new_one()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn swap(a: int[], b: int[], n: int): int {
                var xs = a;
                var s = 0;
                for (i in 0..n) {
                    s = s + xs[i % 2];
                    xs = b;
                }
                return s;
            }
            fn main(): void {
                println(f"{swap([1, 2], [10, 20, 30], 5)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("61\n", output);
        Assert.True(Blocks(c) >= 1);
    }

    [Fact]
    public void A_narrow_counter_keeps_its_poll_and_its_range()
    {
        var (exit, output, _) = Both("""
            import std.io { println };

            fn count(n: uint8): int {
                var s = 0;
                for (i in 0..n) { s = s + 1; }
                return s;
            }
            fn main(): void {
                println(f"{count(0)} {count(200)} {count(255)}");
            }
            """, out var c);
        Assert.Equal(0, exit);
        Assert.Equal("0 200 255\n", output);
        Assert.Equal(0, Blocks(c));
    }

    [Fact]
    public void Under_Boehm_which_does_not_poll_a_block_counts_nothing_and_adds_up_the_same()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            fn fill(xs: int[], n: int): int {
                var s = 0;
                for (i in 0..n) { xs[i] = i; s = s + xs[i] % 5; }
                return s;
            }
            fn main(): void {
                println(f"{fill([0] * 4000, 4000)}");
            }
            """));
        var (exit, _, error) = Run("build", "--profile", "release", "--gc", "boehm", "-C", dir);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var ran = Lyric5.Toolchain.ProcessRunner.Run(
            Path.Combine(dir, "out", "release", host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
        Assert.Equal(0, ran.ExitCode);
        Assert.Equal("7998\n".Replace("7998", Enumerable.Range(0, 4000).Sum(i => i % 5).ToString()), ran.Stdout.Replace("\r\n", "\n"));
    }
}
