using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>a += b</c> is <c>a = a.add(b)</c> on any <c>var</c> place (05 §6 rule 4), and what leads to the
/// place is evaluated once, before the value (08 §3 rules 1, 2).
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class CompoundPlaceTests
{
    private static void Says(string expected, string main, string profile)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = Run("build", "-C", dir, "--profile", profile);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix);
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal(expected.Replace("|", "\n") + "\n", ran.Stdout.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void A_compound_writes_every_var_place(string profile) => Says(
        "field 12|nested 12|array 12|list 12|slice 12|inline 12|this field 12|self 12|captured 12|global 12|value 12 12|block 6",
        """
        import std.io { println };
        import std.core { Add };

        struct V :: Add {
            x: int,
            pad: int,
            fn add(rhs: V): V { return V { x = this.x * 10 + rhs.x, pad = 0 }; }
            mut fn grow(): void { this += one(2); }
        }

        struct P { var x: int }
        extend P :: [Add] { type Out = P; fn add(rhs: P): P { return P { x = this.x + rhs.x }; } }

        struct W { var v: V }
        struct S { var w: W }

        class Box {
            var v: V,
            fn put(): void { this.v += one(2); }
        }

        fn one(x: int): V { return V { x = x, pad = 0 }; }

        var total: V = V { x = 1, pad = 0 };

        fn main(): void {
            var h = W { v = one(1) };
            h.v += one(2);
            println(f"field {h.v.x}");

            var s = S { w = W { v = one(1) } };
            s.w.v += one(2);
            println(f"nested {s.w.v.x}");

            let a = [one(1)];
            a[0] += one(2);
            println(f"array {a[0].x}");

            let l = List<V>.of([one(1)]);
            l[0] += one(2);
            println(f"list {l[0].x}");

            let whole = [one(0), one(1)];
            let part = whole[1..];
            part[0] += one(2);
            println(f"slice {whole[1].x}");

            var fixed: V[1] = [one(1)];
            fixed[0] += one(2);
            println(f"inline {fixed[0].x}");

            let b = Box { v = one(1) };
            b.put();
            println(f"this field {b.v.x}");

            var g = one(1);
            g.grow();
            println(f"self {g.x}");

            var c = one(1);
            let add = () => { c += one(2); };
            add();
            println(f"captured {c.x}");

            total += one(2);
            println(f"global {total.x}");

            var k = W { v = one(1) };
            let got = k.v += one(2);
            println(f"value {got.x} {k.v.x}");

            var ps = [P { x = 4 }];
            ps[0] += P { x = 2 };
            println(f"block {ps[0].x}");
        }
        """, profile);

    /// <summary>The receiver and the index once, before the value; the old value is the one read
    /// then, whatever computing the right side writes.</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void What_leads_to_the_place_is_evaluated_once_and_the_old_value_is_held(string profile) => Says(
        "array next 1 12|list next 1 12|field owner 1 12|held 12|held element 12|held list 12",
        """
        import std.io { println };
        import std.core { Add };

        struct V :: Add {
            x: int,
            pad: int,
            fn add(rhs: V): V { return V { x = this.x * 10 + rhs.x, pad = 0 }; }
        }

        class Box { var v: V }

        fn one(x: int): V { return V { x = x, pad = 0 }; }

        var calls: int = 0;
        fn next(): int { calls += 1; return 0; }
        fn owner(b: Box): Box { calls += 1; return b; }
        fn spoil(b: Box): V { b.v = one(7); return one(2); }
        fn spoilArray(a: V[]): V { a[0] = one(7); return one(2); }
        fn spoilList(l: List<V>): V { l[0] = one(7); return one(2); }

        fn main(): void {
            let a = [one(1)];
            a[next()] += one(2);
            println(f"array next {calls} {a[0].x}");

            calls = 0;
            let l = List<V>.of([one(1)]);
            l[next()] += one(2);
            println(f"list next {calls} {l[0].x}");

            calls = 0;
            let b = Box { v = one(1) };
            owner(b).v += one(2);
            println(f"field owner {calls} {b.v.x}");

            let h = Box { v = one(1) };
            h.v += spoil(h);
            println(f"held {h.v.x}");

            let e = [one(1)];
            e[0] += spoilArray(e);
            println(f"held element {e[0].x}");

            let m = List<V>.of([one(1)]);
            m[0] += spoilList(m);
            println(f"held list {m[0].x}");
        }
        """, profile);

    /// <summary>A type's own index, and a scalar beside an own type in one container. An operator
    /// cannot throw: <c>std.core.Add.add</c> throws nothing (<c>LYR-SEM0042</c>).</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void An_own_index_is_read_and_written_once_beside_scalars(string profile) => Says(
        "index 1 1 12|mixed 7 12",
        """
        import std.io { println };
        import std.core { Add, Index, IndexSet };

        struct V :: Add {
            x: int,
            fn add(rhs: V): V { return V { x = this.x * 10 + rhs.x }; }
        }

        struct Shelf :: Index<int> & IndexSet<int> {
            var held: V,
            var reads: int,
            var writes: int,
            type Output = V;
            fn index(k: int): V { return this.held; }
            mut fn setIndex(k: int, v: V): void { this.held = v; this.writes += 1; }
        }

        struct Pair { var n: int, var v: V }

        fn one(x: int): V { return V { x = x }; }

        var calls: int = 0;
        fn next(): int { calls += 1; return 0; }

        fn main(): void {
            var s = Shelf { held = one(1), reads = 0, writes = 0 };
            s[next()] += one(2);
            println(f"index {calls} {s.writes} {s.held.x}");

            let pairs = [Pair { n = 3, v = one(1) }];
            pairs[0].n += 4;
            pairs[0].v += one(2);
            println(f"mixed {pairs[0].n} {pairs[0].v.x}");
        }
        """, profile);

    /// <summary>Through a pointer (03 §2.2, 05 §6 rule 4): <c>p[i]</c> and <c>p.f</c> are places,
    /// and the value read is the one added to, whatever the right side writes there.</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void A_compound_writes_through_a_pointer(string profile) => Says(
        "index 1 12|field 12|held 12|held field 12",
        """
        import std.io { println };
        import std.core { Add };

        @Layout(C)
        struct V :: Add {
            x: int,
            fn add(rhs: V): V { return V { x = this.x * 10 + rhs.x }; }
        }

        @Layout(C)
        struct Cell { var v: V }

        fn one(x: int): V { return V { x = x }; }

        var calls: int = 0;
        fn next(): int { calls += 1; return 0; }
        fn spoil(p: *mut V): V { unsafe { p[0] = one(7); } return one(2); }
        fn spoilField(p: *mut Cell): V { unsafe { p.v = one(7); } return one(2); }

        fn main(): void {
            unsafe {
                var a = one(1);
                let p: *mut V = &a;
                p[next()] += one(2);
                println(f"index {calls} {a.x}");

                var c = Cell { v = one(1) };
                let q: *mut Cell = &c;
                q.v += one(2);
                println(f"field {c.v.x}");

                var b = one(1);
                let r: *mut V = &b;
                r[0] += spoil(r);
                println(f"held {b.x}");

                var d = Cell { v = one(1) };
                let s: *mut Cell = &d;
                s.v += spoilField(s);
                println(f"held field {d.v.x}");
            }
        }
        """, profile);

    [Theory]
    [InlineData("var h = H { v = V { x = 1 } };\n    h.v += 1;", "LYR-SEM0003")]
    [InlineData("let h = H { v = V { x = 1 } };\n    h.v += V { x = 2 };", "LYR-SEM0019")]
    [InlineData("let v = V { x = 1 };\n    v += V { x = 2 };", "LYR-SEM0019")]
    [InlineData("let a = [W { x = 1 }];\n    a[0] += W { x = 2 };", "LYR-SEM0001")]
    [InlineData("var o = O { w = W { x = 1 } };\n    o.w += W { x = 2 };", "LYR-SEM0001")]
    public void What_the_written_form_refuses_the_compound_refuses(string statements, string code)
    {
        const string types = """
            import std.core { Add };
            struct V :: Add { x: int, fn add(rhs: V): V { return rhs; } }
            struct W :: Add { x: int, fn add(rhs: W): int { return 1; } }
            struct H { v: V }
            struct O { var w: W }

            """;
        var dir = Package(("lyric.toml", AppManifest),
            ("src/main.lyr", types + "fn main(): void {\n    " + statements + "\n}\n"));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.NotEqual(0, exit);
        Assert.Contains(code, error);
    }
}
