using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What C's memory holds is asked of an instance too: inside a generic body the checker sees a type
/// parameter, and an object stored there is freed under the program, as the collector does not look
/// into C's memory.
/// </summary>
[Collection("console")]
public class FfiInstanceTests
{
    private static string App(string main) => Package(("lyric.toml", AppManifest), ("src/main.lyr", main));

    /// <summary>Each operation that moves a value — 'alloc', 'Ptr.of', 'read', 'write' —, through a
    /// function, a static method of a generic class, a chain of two and a lambda, is refused at the
    /// call that chose the type.</summary>
    [Fact]
    public void An_instance_that_moves_what_C_does_not_hold_is_refused_at_the_call_that_asks_for_it()
    {
        var root = App("""
            import std.ffi { Ptr, alloc };

            class Node {
                v: int,
            }

            class Cells<T> {
                at: Ptr<T>,

                static fn make(): Cells<T> {
                    unsafe { return Cells<T> { at = alloc<T>(1) }; }
                }
            }

            fn placed<T>(x: T): T {
                var here = x;
                unsafe { return Ptr<T>.of(&here).read(); }
            }

            fn held<T>(x: T): void {
                unsafe {
                    let p = alloc<T>(1);
                    p.write(x);
                }
            }

            fn outer<T>(x: T): void {
                held(x);
            }

            fn main(): void {
                let c = Cells<Node>.make();
                let _ = placed(Node { v = 1 });
                outer("text");
                let run = () => {
                    held((1, 2));
                };
                run();
                let n: ?Node = null;
                held(n);
            }
            """);
        var (exit, _, error) = Run("check", "-C", root, "--color", "never");
        Assert.True(exit != 0, error);
        Assert.Contains("main.lyr:32:13: error[LYR-SEM0099]: 'Cells<Node>.make' is asked for here, and 'alloc' moves", error);
        Assert.Contains("main.lyr:33:13: error[LYR-SEM0099]: 'placed<Node>' is asked for here, and 'Ptr.of' moves", error);
        Assert.Contains("main.lyr:33:13: error[LYR-SEM0099]: 'placed<Node>' is asked for here, and 'Ptr.read' moves", error);
        Assert.Contains("main.lyr:34:5: error[LYR-SEM0099]: 'outer<string>' is asked for here, and 'Ptr.write' moves", error);
        Assert.Contains("main.lyr:34:5: error[LYR-SEM0099]: 'outer<string>' is asked for here, and 'alloc' moves", error);
        Assert.Contains("main.lyr:36:9: error[LYR-SEM0099]: 'held<(int, int)>' is asked for here, and 'Ptr.write' moves", error);
        Assert.Contains("main.lyr:36:9: error[LYR-SEM0099]: 'held<(int, int)>' is asked for here, and 'alloc' moves", error);
        Assert.Contains("main.lyr:40:5: error[LYR-SEM0099]: 'held<?Node>' is asked for here, and 'Ptr.write' moves", error);
        Assert.Contains("main.lyr:40:5: error[LYR-SEM0099]: 'held<?Node>' is asked for here, and 'alloc' moves", error);
    }

    [Fact]
    public void Instances_over_what_C_holds_run()
    {
        var root = App("""
            import std.io { println };
            import std.ffi { Ptr, alloc, free };

            @Layout(C)
            struct Point {
                x: int32,
                y: float,
            }

            class Cells<T> {
                at: Ptr<T>,

                fn set(x: T): void {
                    unsafe { this.at.write(x); }
                }

                fn get(): T {
                    unsafe { return this.at.read(); }
                }
            }

            fn once<T>(x: T): T {
                unsafe {
                    let p = alloc<T>(1);
                    p.write(x);
                    let back = p.read();
                    free(p);
                    return back;
                }
            }

            fn placed<T>(x: T): T {
                var here = x;
                unsafe { return Ptr<T>.of(&here).read(); }
            }

            fn main(): void {
                println(f"{once<int>(1)} {once(2.5)} {once(true)} {once('c')} {once(Point { x = 3, y = 4.0 }).x}");
                println(f"{placed(5)} {placed(Point { x = 6, y = 7.0 }).x}");
                unsafe {
                    let c = Cells<uint8> { at = alloc<uint8>(1) };
                    c.set(8u8);
                    println(f"{c.get()} {once(once(c.at).address() != (0 as uint))}");
                    free(c.at);
                }
            }
            """);
        Assert.Equal("1 2.5 true c 3\n5 6\n8 true\n", BuildAndRun(root, "app", "build", "-C", root));
    }
}
