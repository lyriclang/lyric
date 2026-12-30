using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary><c>std.gc</c>'s <c>Weak&lt;T&gt;</c> and the debug profile's warning about a Closeable
/// object nothing closed, with both collectors.</summary>
[Collection("console")]
public class WeakTests
{
    public static TheoryData<string, string> Builds => new()
    {
        { "debug", "immix" },
        { "release", "immix" },
        { "debug", "boehm" },
        { "release", "boehm" },
    };

    private static (int Exit, string Out, string Err) Run(string source, string profile, string collector)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", source));
        var (built, _, said) = RunRaw("build", "-C", dir, "--profile", profile, "--gc", collector);
        Assert.True(built == 0, said);
        var program = Directory.GetFiles(Path.Combine(dir, "out", profile), "app" + Target.Host.ExecutableSuffix,
            SearchOption.AllDirectories).Single();
        var result = ProcessRunner.Run(program, [], TimeSpan.FromMinutes(5));
        return (result.ExitCode, result.Stdout.Replace("\r\n", "\n"), result.Stderr.Replace("\r\n", "\n"));
    }

    /// <summary>The stacks are read conservatively, so many objects made in a function of their own,
    /// and most of them gone. The control: those something holds are all there.</summary>
    [Theory]
    [MemberData(nameof(Builds))]
    public void A_weak_reference_is_empty_once_nothing_else_holds_the_object(string profile, string collector)
    {
        var (exit, output, error) = Run("""
            import std.io { println };
            import std.core { arrayOf };
            import std.gc;
            import std.gc { Weak };

            class Item {
                n: int,
            }

            class Holder {
                var weak: ?Weak<Item> = null,
            }

            fn dropped(count: int): Weak<Item>[] {
                return arrayOf(count, (i) => Weak<Item>.new(Item { n = i }));
            }

            // old holders, each given a weak reference to a young object
            fn fill(holders: Holder[], strong: Item[]): void {
                for (i in 0..holders.length()) {
                    holders[i].weak = Weak<Item>.new(strong[i]);
                }
            }

            fn alive(weaks: Weak<Item>[]): int {
                var n = 0;
                for (weak in weaks) {
                    if (weak.get() != null) {
                        n += 1;
                    }
                }
                return n;
            }

            fn right(holders: Holder[]): int {
                var n = 0;
                for (i in 0..holders.length()) {
                    if (let weak = holders[i].weak) {
                        if (let item = weak.get()) {
                            if (item.n == i) {
                                n += 1;
                            }
                        }
                    }
                }
                return n;
            }

            fn main(): void {
                let strong = arrayOf(1000, (i) => Item { n = i });
                let kept = arrayOf(1000, (i) => Weak<Item>.new(strong[i]));
                let gone = dropped(1000);
                let holders = arrayOf(1000, (_) => Holder { });
                gc.collect();
                let young = arrayOf(1000, (i) => Item { n = i });
                fill(holders, young);
                // young collections, then full ones
                var last = "";
                for (i in 0..600_000) {
                    last = f"item {i}";
                }
                println(f"held: {alive(kept)}, through old objects: {right(holders)}");
                gc.collect();
                gc.collect();
                println(f"held: {alive(kept)}, through old objects: {right(holders)}");
                println(f"gone: {alive(gone) < 100}");
                println(f"{strong.length()} {young.length()} {last.length() > 0}");
            }

            """, profile, collector);
        Assert.True(exit == 0, error);
        Assert.Equal("""
            held: 1000, through old objects: 1000
            held: 1000, through old objects: 1000
            gone: true
            1000 1000 true

            """.Replace("\r\n", "\n"), output);
    }

    /// <summary>A young collection does not look at the weak references that lived through one.</summary>
    [Fact]
    public void A_young_collection_leaves_the_old_weak_references_alone()
    {
        var (exit, output, error) = Run("""
            import std.io { println };
            import std.core { arrayOf };
            import std.gc;
            import std.gc { Weak };

            extern "C" fn lyr_gc_weaks_examined(): int;

            class Item {
                n: int,
            }

            fn main(): void {
                let strong = arrayOf(100_000, (i) => Item { n = i });
                let weaks = arrayOf(100_000, (i) => Weak<Item>.new(strong[i]));
                gc.collect();
                let before = gc.stats();
                let examined = lyr_gc_weaks_examined();
                var last = "";
                for (i in 0..600_000) {
                    last = f"item {i}";
                }
                let after = gc.stats();
                println(after.youngCollections > before.youngCollections);
                println(after.fullCollections == before.fullCollections);
                println(lyr_gc_weaks_examined() - examined);
                println(f"{weaks.length()} {last.length() > 0}");
            }

            """, "release", "immix");
        Assert.True(exit == 0, error);
        Assert.Equal("true\ntrue\n0\n100000 true\n", output);
    }

    [Fact]
    public void Weak_refers_to_objects_of_a_class_alone()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.gc { Weak };

            struct Point {
                x: int,
            }

            fn main(): void {
                let weak = Weak<Point>.new(Point { x = 1 });
            }

            """));
        var (exit, _, error) = RunRaw("check", "-C", dir);
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-CT0008", error);
        Assert.Contains("Weak<T> refers to an object of a class", error);
    }

    private const string Leaks = """
        import std.io { println, ByteBuffer, BufWriter };
        import std.core { Closeable };
        import std.gc;

        class Door :: [Closeable] {
            pub fn close(): void {}
        }

        class Gate :: [Closeable] {
            pub fn close(): void throws Stuck {
                throw Stuck { };
            }
        }

        class Stuck :: [Error] {
            pub fn message(): string { return "stuck"; }
        }

        fn use(door: Door): void {}

        fn leave(count: int): void {
            for (i in 0..count) {
                let door = Door { };
                use(door);
            }
        }

        fn shut(count: int): void {
            for (i in 0..count) {
                let door = Door { };
                door.close();
                using let other = Door { };
                use(other);
                let gate = Gate { };
                try {
                    gate.close();
                } catch (e: Stuck) {}
            }
        }

        fn main(): void {
            shut(1000);
            gc.collect();
            gc.collect();
            println("closed ones collected");
            leave(1000);
            gc.collect();
            gc.collect();
            println("done");
        }

        """;

    [Theory]
    [InlineData("immix")]
    [InlineData("boehm")]
    public void A_debug_build_says_which_objects_nothing_closed(string collector)
    {
        var (exit, output, error) = Run(Leaks, "debug", collector);
        Assert.True(exit == 0, error);
        Assert.Equal("closed ones collected\ndone\n", output);
        Assert.Contains("Door was collected without close()", error.Replace("Door were", "Door was"));
        Assert.DoesNotContain("Gate", error);
        // all of one type in one line, with their number
        var lines = error.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, line => Assert.StartsWith("warning: ", line));
        Assert.True(lines.Length < 20, error);
    }

    /// <summary>One leak, one line: the file the iterator of <c>std.fs.lines</c> opened is its own.</summary>
    [Theory]
    [InlineData("immix")]
    [InlineData("boehm")]
    public void Lines_left_early_are_one_warning_that_names_the_iterator(string collector)
    {
        var (exit, output, error) = Run("""
            import std.fs;
            import std.gc;
            import std.io { println };

            fn firsts(path: string): void {
                for (_ in 0..50) {
                    try! fs.lines(path).map((l) => l).first();
                }
            }

            fn main(): void {
                let path = f"{try! fs.tempDir()}/lyric-lines-left.txt";
                try! fs.writeText(path, "a\nb\n");
                firsts(path);
                gc.collect();
                gc.collect();
                println("done");
            }
            """, "debug", collector);
        Assert.True(exit == 0, error);
        Assert.Equal("done\n", output);
        Assert.Contains("std.fs.FileLinesIter were collected without close()", error);
        Assert.DoesNotContain("std.fs.File ", error);
        Assert.DoesNotContain("MapIter", error);
    }

    [Theory]
    [InlineData("immix")]
    [InlineData("boehm")]
    public void A_release_build_says_nothing(string collector)
    {
        var (exit, output, error) = Run(Leaks, "release", collector);
        Assert.True(exit == 0, error);
        Assert.Equal("closed ones collected\ndone\n", output);
        Assert.Equal("", error);
    }

    private static void AssertComptime(string source, string said)
    {
        var (exit, output, error) = Run(source, "debug", "immix");
        Assert.True(exit == 0, error);
        Assert.Equal(said, output.Trim());
    }

    [Fact]
    public void Compile_time_code_builds_and_closes_a_closeable_object()
        => AssertComptime("""
            import std.io { println, ByteBuffer, BufWriter };
            import std.core { Closeable };

            class Door :: [Closeable] {
                n: int,

                pub fn close(): void {}
            }

            fn doors(): int {
                let door = Door { n = 1 };
                door.close();
                let buffered = BufWriter.new(ByteBuffer.new());
                try! buffered.close();
                return door.n;
            }

            fn main(): void {
                println(comptime doors());
            }
            """, "1");

    [Fact]
    public void Compile_time_code_reads_a_weak_object()
        => AssertComptime("""
            import std.io { println };
            import std.gc { Weak };

            class Door {
                n: int,
            }

            fn weak(): int {
                let door = Door { n = 2 };
                let held = Weak<Door>.new(door);
                return (held.get())!.n;
            }

            fn main(): void {
                println(comptime weak());
            }
            """, "2");
}
