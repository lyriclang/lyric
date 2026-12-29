using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// Left to right, everywhere (08 §5 rule 1): what is evaluated first is the value it was then,
/// whatever the rest of the expression writes afterwards. A struct, an enum, an optional of one and
/// an inline array were handed on as their place, so that <c>box.v + box.change()</c> computed with
/// what <c>change</c> had written; and some calls evaluated their arguments before their receiver.
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class EvaluationOrderTests
{
    private const string Native = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string Cells = """
        #include <stdint.h>
        typedef struct { int32_t x; int32_t y; } Q;
        typedef struct { Q q; int32_t n; } P;
        static P cells[1];
        P *cells_reset(void) { cells[0].q.x = 1; cells[0].q.y = 0; cells[0].n = 1; return cells; }

        """;

    private static string Output(string main, string profile, string? c = null)
    {
        var dir = c is null
            ? Package(("lyric.toml", AppManifest), ("src/main.lyr", main))
            : Package(("lyric.toml", Native), ("native/cells.c", c), ("src/main.lyr", main));
        var (exit, _, error) = Run("build", "-C", dir, "--profile", profile);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix);
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        return ran.Stdout.Replace("\r\n", "\n");
    }

    private static void Says(string expected, string main, string profile) =>
        Assert.Equal(expected.Replace("|", "\n") + "\n", Output(main, profile));

    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void A_receiver_is_the_value_it_was_before_its_arguments(string profile) => Says(
        "operator 12|field 12|equals false|less true|index 12|chain 12|compound 12|captured 12|element 12|"
        + "tuple part 12|nested 12|extension 12|default 120|global 12|local mut 12|place 12|this 12|constraint 12",
        """
        import std.io { println };
        import std.core { Add, Equatable, Index, Ordered, Ordering };

        interface Named {
            fn tag(o: int): int;
            fn twice(o: int): int { return this.tag(o) * 10; }
        }

        struct V :: Add & Equatable & Ordered & Index<int> & Named {
            x: int,
            pad: int,
            type Output = int;
            fn add(rhs: V): V { return V { x = this.x * 10 + rhs.x, pad = 0 }; }
            fn equals(rhs: V): bool { return this.x == rhs.x; }
            fn compare(rhs: V): ?Ordering {
                return if (this.x < rhs.x) Ordering.Less else if (this.x > rhs.x) Ordering.Greater else Ordering.Equal;
            }
            fn index(i: int): int { return this.x * 10 + i; }
            fn tag(o: int): int { return this.x * 10 + o; }
        }

        extend V { fn ext(o: int): int { return this.x * 10 + o; } }

        struct W { var v: V }

        struct Count {
            var x: int,
            var pad: int,
            mut fn bump(): int { this.x = 2; return 2; }
            fn with2(o: int): int { return this.x * 10 + o; }
        }

        struct Holder {
            var v: V,
            mut fn change(): int { this.v = one(2); return 2; }
            mut fn run(): int { return this.v.tag(this.change()); }
        }

        fn one(x: int): V { return V { x = x, pad = 0 }; }

        class Box {
            var v: V,
            var w: W,
            var opt: ?V,
            var t: (V, int),
            mut fn change(): V {
                this.v = one(2);
                this.w = W { v = one(2) };
                this.opt = one(2);
                this.t = (one(2), 2);
                return this.v;
            }
        }

        fn box1(): Box { return Box { v = one(1), w = W { v = one(1) }, opt = one(1), t = (one(1), 1) }; }

        var g = one(1);
        fn setG(): int { g = one(2); return 2; }

        fn set(&v: V): int { v = one(2); return 2; }

        fn generic<T :: Named>(t: T, other: fn() -> int): int { return t.tag(other()); }

        fn main() {
            let a = box1();
            println(f"operator {(a.v + a.change()).x}");
            let a2 = box1();
            println(f"field {a2.v.tag(a2.change().x)}");
            let b = box1();
            println(f"equals {b.v == b.change()}");
            let c = box1();
            println(f"less {c.v < c.change()}");
            let d = box1();
            println(f"index {d.v[d.change().x]}");
            let e = box1();
            println(f"chain {e.opt?.tag(e.change().x) ?? -1}");
            var s = one(1);
            s += (s = one(2));
            println(f"compound {s.x}");
            var held = one(1);
            let write = () => { held = one(2); return 2; };
            println(f"captured {held.tag(write())}");
            var xs = [one(1)];
            println(f"element {xs[0].tag((xs[0] = one(2)).x)}");
            let f = box1();
            println(f"tuple part {f.t.0.tag(f.change().x)}");
            let h = box1();
            println(f"nested {h.w.v.tag(h.change().x)}");
            let i = box1();
            println(f"extension {i.v.ext(i.change().x)}");
            let j = box1();
            println(f"default {j.v.twice(j.change().x)}");
            println(f"global {g.tag(setG())}");
            var k = Count { x = 1, pad = 0 };
            println(f"local mut {k.with2(k.bump())}");
            var p = one(1);
            println(f"place {p.tag(set(&p))}");
            var q = Holder { v = one(1) };
            println(f"this {q.run()}");
            let l = box1();
            println(f"constraint {generic(l.v, () => l.change().x)}");
        }
        """, profile);

    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void A_value_held_as_an_argument_or_a_part_is_the_value_it_was(string profile) => Says(
        "enum argument 10|optional argument 10|inline argument 10|inline equals true|tuple equals false|"
        + "optional equals false|enum in array 1|enum in struct 1|return 1|return enum 1|comptime 12",
        """
        import std.io { println };

        enum E { One(int), Two(int) }

        struct V { x: int, pad: int, fn tag(o: int): int { return this.x * 10 + o; } }

        struct S { e: E, k: int }

        class Box {
            var e: E,
            var opt: ?(V, int),
            var arr: int[2],
            var v: V,
            var pair: (int, int),
            var plain: ?int,
            mut fn change(): int {
                this.e = E.Two(2);
                this.opt = (V { x = 2, pad = 0 }, 2);
                this.arr = [2, 2];
                this.v = V { x = 2, pad = 0 };
                this.pair = (2, 2);
                this.plain = 2;
                return 0;
            }
        }

        fn box1(): Box {
            return Box { e = E.One(1), opt = (V { x = 1, pad = 0 }, 1), arr = [1, 1], v = V { x = 1, pad = 0 },
                         pair = (1, 1), plain = 1 };
        }

        fn n(e: E): int { return match (e) { .One(x) => x, .Two(x) => x }; }
        fn en(e: E, k: int): int { return n(e) * 10 + k; }
        fn op(o: ?(V, int), k: int): int { return o!.0.x * 10 + k; }
        fn ar(a: int[2], k: int): int { return a[0] * 10 + k; }

        fn early(b: Box): V { defer b.change(); return b.v; }
        fn earlyE(b: Box): E { defer b.change(); return b.e; }

        fn own(): int {
            let box = box1();
            let two = () => { box.change(); return 2; };
            return box.v.tag(two());
        }

        fn main() {
            let a = box1();
            println(f"enum argument {en(a.e, a.change())}");
            let b = box1();
            println(f"optional argument {op(b.opt, b.change())}");
            let c = box1();
            println(f"inline argument {ar(c.arr, c.change())}");
            let d = box1();
            let same: int[2] = [1, 1];
            println(f"inline equals {d.arr == (if (d.change() == 0) same else same)}");
            let e = box1();
            println(f"tuple equals {e.pair == (e.change() + 2, 2)}");
            let f = box1();
            println(f"optional equals {f.plain == f.change() + 2}");
            let g = box1();
            let both = [g.e, E.One(g.change())];
            println(f"enum in array {n(both[0])}");
            let h = box1();
            let s = S { e = h.e, k = h.change() };
            println(f"enum in struct {n(s.e)}");
            println(f"return {early(box1()).x}");
            println(f"return enum {n(earlyE(box1()))}");
            println(f"comptime {comptime own()}");
        }
        """, profile);

    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void A_receiver_is_evaluated_before_its_arguments(string profile) => Says(
        "receiver|argument|default|receiver|argument|default on a class|receiver|argument|constraint|"
        + "receiver|argument|constraint default|receiver|argument|constraint blanket",
        """
        import std.io { println };

        interface Named {
            fn tag(x: int): int;
            fn twice(x: int): int { return this.tag(x) * 2; }
        }

        class C :: Named {
            n: int,
            fn tag(x: int): int { return this.n + x; }
        }

        extend<T :: Named> T { fn blanket(x: int): int { return x; } }

        fn r(): C { println("receiver"); return C { n = 1 }; }
        fn a(): int { println("argument"); return 1; }

        fn viaConstraint<T :: Named>(make: fn() -> T) {
            make().tag(a());
            println("constraint");
            make().twice(a());
            println("constraint default");
            make().blanket(a());
            println("constraint blanket");
        }

        fn main() {
            r().tag(a());
            println("default");
            r().twice(a());
            println("default on a class");
            viaConstraint<C>(() => r());
        }
        """, profile);

    /// <summary>A place behind a raw pointer is a place like any other: what is read through it
    /// is the value it was, and a 'mut fn' is called on the memory itself.</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void A_value_read_through_a_pointer_is_the_value_it_was(string profile) => Assert.Equal(
        "element 12\nfield 12\noperand 12\npart 1\nequality true\nplace 22\n",
        Output("""
            import std.core { Add, Equatable };
            import std.io { println };

            @Layout(C)
            struct Q :: Add<Q> & Equatable {
                var x: int32,
                var y: int32,
                type Out = Q;
                fn add(rhs: Q): Q { return Q { x = this.x * 10i32 + rhs.x, y = 0i32 }; }
                fn equals(rhs: Q): bool { return this.x == rhs.x; }
                fn tag(o: int32): int32 { return this.x * 10i32 + o; }
            }

            @Layout(C)
            struct P {
                var q: Q,
                var n: int32,
                fn tag(o: int32): int32 { return this.q.x * 10i32 + o; }
                mut fn take(o: int32): int32 { return this.q.x * 10i32 + o; }
            }

            extern "C" { fn cells_reset(): *mut P; }

            fn change(p: *mut P): int32 {
                unsafe { p[0].q.x = 2i32; }
                return 2i32;
            }

            fn changed(p: *mut P): Q {
                let two = change(p);
                return Q { x = two, y = 0i32 };
            }

            fn main(): void {
                unsafe {
                    var p = cells_reset();
                    println(f"element {p[0].tag(change(p))}");
                    p = cells_reset();
                    println(f"field {p.q.tag(change(p))}");
                    p = cells_reset();
                    println(f"operand {(p[0].q + changed(p)).x}");
                    p = cells_reset();
                    let both = (p[0].q, change(p));
                    println(f"part {both.0.x}");
                    p = cells_reset();
                    let one = Q { x = 1i32, y = 0i32 };
                    println(f"equality {p[0].q == (if (change(p) == 2i32) one else one)}");
                    p = cells_reset();
                    println(f"place {p[0].take(change(p))}");
                }
            }
            """, profile, Cells));

    /// <summary>The operator blocks of a generic type and of a scalar on the left: the left operand
    /// before the right one, each the value it was.</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void An_operator_of_a_block_takes_its_operands_in_order(string profile) => Says(
        "block 1|scalar left 212|scalar field 12|left writes 12|receiver|argument",
        """
        import std.core { Add, Mul };
        import std.io { println };

        struct V :: [Add<V>] {
            x: int,
            type Out = V;
            fn add(rhs: V): V { return V { x = this.x * 10 + rhs.x }; }
        }

        extend int :: [Mul<V>] {
            type Out = V;
            fn mul(v: V): V { return V { x = this * 10 + v.x }; }
        }

        struct W<T> { a: T, b: T }

        extend<T> W<T> :: [Add<T>] {
            type Out = W<T>;
            fn add(rhs: T): W<T> { return W<T> { a = this.a, b = rhs }; }
        }

        class Box {
            var v: V,
            var w: W<int>,
            var k: int,
            mut fn change(): V {
                this.v = V { x = 2 };
                this.k = 2;
                return this.v;
            }
            mut fn changeW(): int {
                this.w = W<int> { a = 2, b = 2 };
                return 2;
            }
        }

        fn box1(): Box { return Box { v = V { x = 1 }, w = W<int> { a = 1, b = 1 }, k = 1 }; }

        fn writes(b: Box): int {
            b.v = V { x = 2 };
            return 1;
        }

        fn made(): W<int> {
            println("receiver");
            return W<int> { a = 1, b = 1 };
        }

        fn argument(): int {
            println("argument");
            return 1;
        }

        fn main(): void {
            let a = box1();
            println(f"block {(a.w + a.changeW()).a}");
            let b = box1();
            println(f"scalar left {(2 * b.v + b.change()).x}");
            let c = box1();
            println(f"scalar field {(c.k * c.change()).x}");
            let d = box1();
            println(f"left writes {(writes(d) * d.v).x}");
            let both = made() + argument();
        }
        """, profile);
}
