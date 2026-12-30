using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>std.ffi</c>'s <c>keepAlive</c>: an array whose address lies only in raw memory, which the
/// collector does not follow, holds its elements up to the call. The same program without the
/// call reads what the collector put there since. Through <c>Main</c>, so in the console
/// collection.
/// </summary>
[Collection("console")]
public class KeepAliveTests
{
    private static string Program(string manifest, string last) => Package(("lyric.toml", manifest), ("src/main.lyr", $$"""
        import std.core { blackBox };
        import std.ffi { alloc, free, keepAlive };
        import std.io { println };

        fn many(n: int): int[] {
            return [n, n, n, n, n, n, n, n];
        }

        fn churn(): int {
            var sum = 0;
            for (i in 0..5000000) {
                let other = blackBox(many(1));
                sum += other[i % 8];
            }
            return sum;
        }

        fn main(): void {
            unsafe {
                let slot = alloc<*mut int>(1);
                let xs = many(90);
                slot[0] = xs.asPtr();
                let sum = churn();
                println(f"{slot[0][5]} {sum}");
                {{last}}
                free(slot);
            }
        }
        """));

    /// <summary>Builds <paramref name="dir"/> in <paramref name="profile"/> and runs the binary.</summary>
    private static string Released(string dir, string profile)
    {
        var (exit, _, error) = Run("build", "-C", dir, "--profile", profile);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var ran = Lyric5.Toolchain.ProcessRunner.Run(
            Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(2));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        return ran.Stdout.Replace("\r\n", "\n");
    }

    [Theory]
    [InlineData("")]
    [InlineData("lto = true")]
    [InlineData("gc = \"boehm\"")]
    public void What_it_names_lives_up_to_the_call(string profile)
    {
        var manifest = $"{AppManifest}\n[profile.release]\n{profile}\n";

        var held = Program(manifest, "keepAlive(xs);");
        Assert.Equal("90 5000000\n", Released(held, "release"));

        // the control: without the call the array is gone before the read
        var dropped = Program(manifest, "");
        Assert.NotEqual("90 5000000\n", Released(dropped, "release"));
    }

    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void It_takes_any_value_and_changes_none(string profile)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.ffi { keepAlive };
            import std.io { println };

            class Node { var n: int, }
            struct Held { xs: int[], node: Node, n: int }

            fn main(): void {
                var xs = [1, 2, 3];
                let held = Held { xs = xs, node = Node { n = 4 }, n = 5 };
                let text = f"{held.n}";
                let add = (n: int) => n + held.node.n;
                let gone: ?Node = null;
                keepAlive(xs);
                keepAlive(xs[0..2]);
                keepAlive(text);
                keepAlive(held.node);
                keepAlive(add);
                keepAlive(held);
                keepAlive((1, text));
                keepAlive(gone);
                keepAlive(7);
                keepAlive(2.5);
                let later: fn(int[]) -> void = keepAlive<int[]>;
                later(xs);
                xs[0] = 9;
                println(f"{xs[0]} {held.xs[0]} {text} {add(1)} {held.n}");
            }
            """));

        Assert.Equal("9 9 5 5 5\n", Released(dir, profile));
    }
}
