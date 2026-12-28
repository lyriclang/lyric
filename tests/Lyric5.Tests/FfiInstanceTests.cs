using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// What C's memory holds is asked of an instance too: inside a generic body the checker sees a type
/// parameter, and an object stored there is freed under the program, as the collector does not look
/// into C's memory. A value that holds no reference loses nothing there, and passes.
/// </summary>
[Collection("console")]
public class FfiInstanceTests
{
    private static string App(string main) => Package(("lyric.toml", AppManifest), ("src/main.lyr", main));

    /// <summary>Each operation that moves a value — 'alloc', 'Ptr.of', 'read', 'write' —, through a
    /// function, a static method of a generic class, a chain of two and a lambda, is refused at the
    /// call that chose the type.</summary>
    [Fact]
    public void An_instance_that_moves_a_reference_is_refused_at_the_call_that_asks_for_it()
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
                    held((1, "two"));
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
        Assert.Contains("main.lyr:36:9: error[LYR-SEM0099]: 'held<(int, string)>' is asked for here, and 'Ptr.write' moves", error);
        Assert.Contains("main.lyr:36:9: error[LYR-SEM0099]: 'held<(int, string)>' is asked for here, and 'alloc' moves", error);
        Assert.Contains("main.lyr:40:5: error[LYR-SEM0099]: 'held<?Node>' is asked for here, and 'Ptr.write' moves", error);
        Assert.Contains("main.lyr:40:5: error[LYR-SEM0099]: 'held<?Node>' is asked for here, and 'alloc' moves", error);
    }

    /// <summary>A reference counts however deep the value holds it, and every kind that is one:
    /// an object, a string, an array, a view, a function, an interface value, a coroutine; through
    /// a struct, a variant, a tuple, an optional, an inline array and instances of each other.</summary>
    [Fact]
    public void Every_type_that_holds_a_reference_is_refused()
    {
        string[] held =
        [
            "Node", "string", "int[]", "Slice<int>", "fn() -> int", "Named", "Coroutine<int>", "Texted", "Wrapped",
            "Called", "Seen", "Viewed", "?Node", "?string", "(int, string)", "Three", "Held<Held<string>>",
            "?(int, Held<?int[]>)", "Tree", "Late", "Listed", "GcHandle<Node>",
        ];
        var root = App($$"""
            import std.ffi { Ptr, alloc, GcHandle };
            import std.collections { List };

            class Node { v: int }
            interface Named { fn name(): int; }
            struct Texted { x: int, t: string }
            struct Wrapped { value: Node }
            struct Called { f: fn() -> int }
            struct Seen { n: Named }
            struct Viewed { s: Slice<int> }
            struct Held<T> { held: T }
            struct Three { r: string[3] }
            struct Listed { kids: List<Listed> }
            enum Tree { Leaf, Branch(Box<Tree>, int) }
            enum Late { No, Yes(int, string) }

            fn kept<T>(): void {
                unsafe { let _ = alloc<T>(1); }
            }

            fn main(): void {
            {{string.Join('\n', held.Select(t => $"    kept<{t}>();"))}}
            }
            """);
        var (exit, _, error) = Run("check", "-C", root, "--color", "never");
        Assert.True(exit != 0, error);
        foreach (var type in held)
            Assert.Contains($"error[LYR-SEM0099]: 'kept<{type}>' is asked for here, and 'alloc' moves a '{type}'", error);
    }

    /// <summary>What holds no reference passes, whether or not C holds it, and arrives whole:
    /// thousands of each kind written through a generic function and read after many
    /// collections.</summary>
    [Fact]
    public void Values_without_a_reference_arrive_whole_after_collections()
    {
        var root = App(PlainValues);
        Assert.Equal("points: 0\nmixed: 0\nshapes: 0\noptions: 0\nints: 0\ndeeps: 0\ntuples: 0\nids: 0\nptrs: 0\n",
            BuildAndRun(root, "app", "build", "-C", root));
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

    private const string PlainValues = """
        import std.ffi { Ptr, alloc, free };
        import std.io { println };

        struct Point { x: int, y: int }
        struct Mixed { a: uint8, b: float, c: bool, d: char, e: float32 }
        enum Shape { Dot, Circle(float), Rect(int, int), At(Point) }
        struct Holder<T> { held: T, count: uint8 }
        struct Deep { inner: Holder<Holder<?Point>>, shape: ?Shape, pair: (int, uint8), row: uint16[5] }
        struct Id { value: int }
        class Node { v: int }

        fn filled<T>(n: int, make: fn(int) -> T): Ptr<T> {
            unsafe {
                let p = alloc<T>(n);
                for (i in 0..n) {
                    p.offset(i).write(make(i));
                }
                return p;
            }
        }

        fn at<T>(p: Ptr<T>, i: int): T {
            unsafe { return p.offset(i).read(); }
        }

        fn churn(): int {
            var sum = 0;
            for (i in 0..400000) {
                let n = Node { v = i };
                let t = f"{n.v}";
                sum += t.length();
            }
            return sum;
        }

        fn shapeOf(i: int): Shape {
            return match (i % 4) {
                0 => Shape.Dot,
                1 => Shape.Circle(i as float),
                2 => Shape.Rect(i, -i),
                _ => Shape.At(Point { x = i, y = i * 2 }),
            };
        }

        fn worth(s: Shape): int {
            return match (s) {
                .Dot => 1,
                .Circle(r) => r as int,
                .Rect(a, b) => a * 3 + b,
                .At(p) => p.x + p.y,
            };
        }

        fn deep(i: int): Deep {
            var row: uint16[5] = [0u16, 0u16, 0u16, 0u16, 0u16];
            for (k in 0..5) {
                row[k] = (i + k) as uint16;
            }
            let none: ?Point = null;
            return Deep {
                inner = Holder<Holder<?Point>> { held = Holder<?Point> { held = if (i % 3 == 0) none else Point { x = i, y = 1 }, count = 2u8 }, count = 3u8 },
                shape = if (i % 5 == 0) null else shapeOf(i),
                pair = (i, 7u8),
                row = row,
            };
        }

        fn deepWorth(d: Deep): int {
            var sum = d.inner.count as int + d.inner.held.count as int + d.pair.0 + d.pair.1 as int;
            if (let p = d.inner.held.held) {
                sum += p.x + p.y;
            }
            if (let s = d.shape) {
                sum += worth(s);
            }
            for (k in 0..5) {
                sum += d.row[k] as int;
            }
            return sum;
        }

        fn check(name: string, lost: int): void {
            println(f"{name}: {lost}");
        }

        fn main(): void {
            let n = 5000;
            let points = filled<Point>(n, (i: int) => Point { x = i, y = -i });
            let mixed = filled<Mixed>(n, (i: int) => Mixed { a = (i % 251) as uint8, b = i as float + 0.5, c = i % 2 == 0, d = 'z', e = 1.5f32 });
            let shapes = filled<Shape>(n, shapeOf);
            let options = filled<?Point>(n, (i: int) => if (i % 2 == 0) null else Point { x = i, y = i });
            let ints = filled<?int>(n, (i: int) => if (i % 2 == 0) null else i);
            let deeps = filled<Deep>(n, deep);
            let tuples = filled<(Point, bool)>(n, (i: int) => (Point { x = i, y = 1 }, i % 7 == 0));
            let ids = filled<Id>(n, (i: int) => Id { value = i });
            let ptrs = filled<Ptr<Point>>(n, (i: int) => { var q = points; unsafe { q = points.offset(i); } return q; });
            let _ = churn();

            var lost = 0;
            for (i in 0..n) { let p = at(points, i); if (p.x != i || p.y != -i) { lost += 1; } }
            check("points", lost);
            lost = 0;
            for (i in 0..n) { let m = at(mixed, i); if (m.a as int != i % 251 || m.b != i as float + 0.5 || m.c != (i % 2 == 0) || m.d != 'z' || m.e != 1.5f32) { lost += 1; } }
            check("mixed", lost);
            lost = 0;
            for (i in 0..n) { if (worth(at(shapes, i)) != worth(shapeOf(i))) { lost += 1; } }
            check("shapes", lost);
            lost = 0;
            for (i in 0..n) { let o = at(options, i); if (let p = o) { if (i % 2 == 0 || p.x != i) { lost += 1; } } else if (i % 2 != 0) { lost += 1; } }
            check("options", lost);
            lost = 0;
            for (i in 0..n) { let o = at(ints, i); if (let v = o) { if (i % 2 == 0 || v != i) { lost += 1; } } else if (i % 2 != 0) { lost += 1; } }
            check("ints", lost);
            lost = 0;
            for (i in 0..n) { if (deepWorth(at(deeps, i)) != deepWorth(deep(i))) { lost += 1; } }
            check("deeps", lost);
            lost = 0;
            for (i in 0..n) { let t = at(tuples, i); if (t.0.x != i || t.1 != (i % 7 == 0)) { lost += 1; } }
            check("tuples", lost);
            lost = 0;
            for (i in 0..n) { if (at(ids, i).value != i) { lost += 1; } }
            check("ids", lost);
            lost = 0;
            for (i in 0..n) { if (at(at(ptrs, i), 0).x != i) { lost += 1; } }
            check("ptrs", lost);
            unsafe {
                free(points);
                free(mixed);
                free(shapes);
                free(options);
                free(ints);
                free(deeps);
                free(tuples);
                free(ids);
                free(ptrs);
            }
        }
        """;
}
