using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A <c>defer</c> runs where it was written: on that receiver, with those values. An inline function
/// sets its body — and the lambdas of its call — in place, and a throw there leaves scopes of both,
/// whose defers were lowered in the context of the throw: a <c>this</c> that was not bound (#1009),
/// or the other side's. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class DeferReplayTests
{
    private static string Output(string main)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        return BuildAndRun(dir, "app", "build", "-C", dir);
    }

    private const string Head = """
        import std.io { println };

        struct Stop :: [Error] { fn message(): string { return "stop"; } }

        fn stop(): void throws Stop { throw Stop { }; }


        """;

    [Fact]
    public void A_defer_of_an_inline_method_runs_on_its_receiver_when_a_lambda_calls_it()
    {
        Assert.Equal("0 1 caught\n0 2\n", Output(Head + """
            class Box {
                var open: int = 0,
                var released: int = 0,

                fn release(): void { this.open -= 1; this.released += 1; }

                inline fn each<E :: [Error]>(body: fn() -> void throws E): void throws E {
                    this.open += 1;
                    defer this.release();
                    try body();
                }
            }

            fn main(): void {
                let b = Box { };
                let f = () => {
                    try { try b.each(() => try stop()); }
                    catch (e) { println(f"{b.open} {b.released} caught"); }
                };
                f();
                try { try b.each(() => { }); } catch (e) { }
                println(f"{b.open} {b.released}");
            }
            """));
    }

    [Fact]
    public void A_throw_out_of_the_lambda_runs_each_defer_on_its_own_receiver()
    {
        Assert.Equal(
            "inner c\nouter b\ncaller a\ncaught\n" +
            "inner c\nouter b\ncaller a\n",
            Output(Head + """
            class Tag {
                var name: string,

                inline fn outer<E :: [Error]>(body: fn() -> void throws E): void throws E {
                    defer println(f"outer {this.name}");
                    try body();
                }

                inline fn inner<E :: [Error]>(body: fn() -> void throws E): void throws E {
                    defer {
                        let line = f"inner {this.name}";
                        println(line);
                    }
                    try body();
                }

                fn run(b: Tag, c: Tag, fail: bool): void throws Stop {
                    defer println(f"caller {this.name}");
                    try b.outer(() => {
                        try c.inner(() => {
                            if (fail) { try stop(); }
                        });
                    });
                }
            }

            fn main(): void {
                let a = Tag { name = "a" };
                let b = Tag { name = "b" };
                let c = Tag { name = "c" };
                try { try a.run(b, c, true); } catch (e) { println("caught"); }
                try { try a.run(b, c, false); } catch (e) { println("caught"); }
            }
            """));
    }

    [Fact]
    public void A_return_out_of_an_inline_body_runs_the_defers_once_on_their_receivers()
    {
        Assert.Equal("got 1\nin b\nout a\n2\n", Output(Head + """
            class Tag {
                var name: string,

                inline fn use(body: fn() -> void): int {
                    defer println(f"in {this.name}");
                    body();
                    return 1;
                }

                fn run(b: Tag): int {
                    defer println(f"out {this.name}");
                    let x = b.use(() => println("got 1"));
                    return x + 1;
                }
            }

            fn main(): void {
                let n = Tag { name = "a" }.run(Tag { name = "b" });
                println(f"{n}");
            }
            """));
    }

    [Fact]
    public void The_same_inline_method_nested_in_itself_keeps_each_expansions_values()
    {
        Assert.Equal("b second\na first\ncaught\n", Output(Head + """
            class Tag {
                var name: string,

                inline fn with<E :: [Error]>(label: string, body: fn() -> void throws E): void throws E {
                    let mine = label;
                    defer println(f"{this.name} {mine}");
                    try body();
                }
            }

            fn main(): void {
                let a = Tag { name = "a" };
                let b = Tag { name = "b" };
                try { try a.with("first", () => try b.with("second", () => try stop())); }
                catch (e) { println("caught"); }
            }
            """));
    }

    [Fact]
    public void A_defer_of_a_mut_method_keeps_the_place_it_was_called_on()
    {
        // 'this' of a mut method is the caller's place; the throw comes out of another struct's
        // inline method, whose receiver is a copy. ('inline mut fn' is refused, LYR-SEM0184.)
        Assert.Equal("pass on x\ncaught\n0 1\n", Output(Head + """
            struct Count {
                var open: int = 0,
                var done: int = 0,

                mut fn release(): void { this.open -= 1; this.done += 1; }

                mut fn run(other: Other): void throws Stop {
                    this.open += 1;
                    defer this.release();
                    try other.pass(() => try stop());
                }
            }

            struct Other {
                var name: string,

                inline fn pass<E :: [Error]>(body: fn() -> void throws E): void throws E {
                    defer println(f"pass on {this.name}");
                    try body();
                }
            }

            fn main(): void {
                var mine = Count { };
                try { try mine.run(Other { name = "x" }); } catch (e) { println("caught"); }
                println(f"{mine.open} {mine.done}");
            }
            """));
    }

    [Fact]
    public void A_throw_in_an_inline_body_runs_the_callers_defer_on_the_caller()
    {
        // No lambda in it: the exit stands in the inline method, the defer in its caller, and
        // 'this' was the inline method's receiver — the other object, without a word.
        Assert.Equal("caller defer on caller, 1\ncaught\n", Output(Head + """
            class Box {
                var name: string,
                var count: int,

                inline fn each(): void throws Stop { try stop(); }

                fn run(other: Box): void throws Stop {
                    let count = this.count;
                    defer println(f"caller defer on {this.name}, {count}");
                    try other.each();
                }
            }

            fn main(): void {
                let a = Box { name = "caller", count = 1 };
                try { try a.run(Box { name = "other", count = 2 }); } catch (e) { println("caught"); }
            }
            """));
    }

    [Fact]
    public void An_error_of_a_defer_arrives_from_every_exit()
    {
        // The second exit a defer was replayed at had no error edge for its call: the error was
        // dropped, and the function went on as if the defer had succeeded.
        Assert.Equal("early\ncaught 1\nlate\ncaught 2\nin early\ncaught 3\nin late\ncaught 4\n", Output(Head + """
            fn run(early: bool): void throws Stop {
                defer try stop();
                if (early) { println("early"); return; }
                println("late");
            }

            class Box {
                var name: string,

                inline fn use(early: bool): int throws Stop {
                    defer try stop();
                    if (early) { println("in early"); return 1; }
                    println("in late");
                    return 2;
                }
            }

            fn main(): void {
                try { try run(true); println("lost"); } catch (e) { println("caught 1"); }
                try { try run(false); println("lost"); } catch (e) { println("caught 2"); }
                let b = Box { name = "b" };
                try { let n = try b.use(true); println(f"lost {n}"); } catch (e) { println("caught 3"); }
                try { let n = try b.use(false); println(f"lost {n}"); } catch (e) { println("caught 4"); }
            }
            """));
    }

    /// <summary>A <c>using let</c> closes at every exit, also with further <c>try</c> in its body:
    /// what the close throws arrives. Here a buffered writer whose target takes nothing, so the
    /// held bytes fail when the writer closes.</summary>
    [Fact]
    public void A_failing_close_arrives_from_a_using_let_with_a_try_in_its_body()
    {
        Assert.Equal(
            "normal\ncaught disk full\nearly\ncaught disk full\nlater\ncaught disk full\nloop\ncaught disk full\n",
            Output("""
                import std.io { println, BufWriter, IoError, Writer };
                import std.task { Cancelled };

                class Full :: Writer {
                    var asked: int = 0,

                    mut fn write(from: Slice<uint8>): int throws [IoError, Cancelled] {
                        this.asked += 1;
                        throw IoError { kind = .Other { code = 0 }, detail = "disk full" };
                    }
                }

                fn ok(): void throws IoError { }

                fn normal(): void throws [IoError, Cancelled] {
                    using let w = BufWriter.new(Full { });
                    let n = try w.write("abc".bytes());
                    try ok();
                    println("normal");
                }

                fn early(stop: bool): void throws [IoError, Cancelled] {
                    using let w = BufWriter.new(Full { });
                    let n = try w.write("abc".bytes());
                    try ok();
                    if (stop) {
                        println("early");
                        return;
                    }
                    try ok();
                    println("late");
                }

                fn later(): void throws [IoError, Cancelled] {
                    using let w = BufWriter.new(Full { });
                    try ok();
                    let n = try w.write("abc".bytes());
                    println("later");
                }

                fn looped(): void throws [IoError, Cancelled] {
                    for (i in 0..2) {
                        using let w = BufWriter.new(Full { });
                        let n = try w.write("abc".bytes());
                        try ok();
                        println("loop");
                    }
                }

                fn main(): void {
                    try { try normal(); println("lost"); } catch (e: IoError) { println(f"caught {e.detail}"); } catch (e) { }
                    try { try early(true); println("lost"); } catch (e: IoError) { println(f"caught {e.detail}"); } catch (e) { }
                    try { try later(); println("lost"); } catch (e: IoError) { println(f"caught {e.detail}"); } catch (e) { }
                    try { try looped(); println("lost"); } catch (e: IoError) { println(f"caught {e.detail}"); } catch (e) { }
                }
                """));
    }
}
