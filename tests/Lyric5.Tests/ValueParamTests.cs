using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>Value parameters, <c>const N: int</c>: an instance per value, and the number inside
/// its bodies.</summary>
[Collection("console")]
public class ValueParamTests
{
    [Fact]
    public void Every_value_makes_its_own_instance()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import app.other { Lane, width };
            import app.other;

            fn half(x: int): int {
                return x / 2;
            }

            const two = 2;
            const eight = half(16);

            struct Vec<T, const N: int> {
                lanes: T[N],

                fn count(): int {
                    return N;
                }

                static fn of(items: T[N]): Vec<T, N> {
                    return Vec<T, N> { lanes = items };
                }
            }

            extend<const N: int> Vec<int, N> {
                fn sum(): int {
                    var total = 0;
                    for (x in this.lanes) {
                        total += x;
                    }
                    return total;
                }

                fn same(other: Vec<int, N>): bool {
                    for (i in 0..N) {
                        if (this.lanes[i] != other.lanes[i]) {
                            return false;
                        }
                    }
                    return this.lanes.length() == N;
                }
            }

            struct Holder {
                a: Lane<width>,
                b: Lane<two>,
                c: Lane<2>,
                d: Lane<other.width>,
                e: Lane<eight>,
            }

            fn width4<const N: int>(): int {
                return N;
            }

            fn twice<const M: int>(): int {
                return width4<M>() * 2;
            }

            fn sum<const K: int>(a: int[K], b: int[K]): int {
                return Vec<int, K>.of(a).sum() + Vec<int, K>.of(b).sum();
            }

            fn main(): void {
                const three = 3;
                let v = Vec<float32, 4> { lanes = [1.0f32, 2.0f32, 3.0f32, 4.0f32] };
                let w = Vec<int, three>.of([1, 2, 3]);
                println(f"{v.count()} {w.count()} {w.sum()} {w.same(w)} {v.lanes} {w.lanes}");
                println(f"{width4<two>()} {width4<three>()} {twice<5>()} {sum<3>([1, 1, 1], [2, 2, 2])}");
                let h = Holder {
                    a = Lane<4> { items = [1, 2, 3, 4] },
                    b = Lane<2> { items = [5, 6] },
                    c = Lane<two> { items = [7, 8] },
                    d = Lane<width> { items = [1, 1, 1, 1] },
                    e = Lane<8> { items = [1, 2, 3, 4, 5, 6, 7, 8] },
                };
                println(f"{h.a.items} {h.c.items} {h.d.items} {h.e.count()} {h.b.items == h.c.items}");
            }
            """), ("src/other.lyr", """
            pub const width: int = 4;

            pub struct Lane<const N: int> {
                pub items: int[N],

                pub fn count(): int {
                    return N;
                }
            }
            """));
        Assert.Equal(
            "4 3 6 true [1.0, 2.0, 3.0, 4.0] [1, 2, 3]\n2 3 10 9\n[1, 2, 3, 4] [7, 8] [1, 1, 1, 1] 8 false\n",
            BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>Blocks with a value parameter, alone and beside a type parameter, and their
    /// operator methods called by name.</summary>
    [Fact]
    public void A_block_takes_a_value_parameter()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { Add, Mul };
            import std.io { println };

            struct Vec<T, const N: int> {
                lanes: T[N],
            }

            extend<const N: int> Vec<float32, N> {
                fn total(): float32 {
                    var sum = 0.0f32;
                    for (x in this.lanes) {
                        sum += x;
                    }
                    return sum;
                }
            }

            extend<T, const N: int> Vec<T, N> {
                fn width(): int {
                    return N;
                }

                fn head(): T {
                    return this.lanes[0];
                }
            }

            extend<const N: int> Vec<int, N> :: Add<Out = Vec<int, N>> & Mul<Out = Vec<int, N>> {
                fn add(rhs: Vec<int, N>): Vec<int, N> {
                    var r = this.lanes;
                    for (i in 0..N) {
                        r[i] = r[i] + rhs.lanes[i];
                    }
                    return Vec<int, N> { lanes = r };
                }

                fn mul(rhs: Vec<int, N>): Vec<int, N> {
                    var r = this.lanes;
                    for (i in 0..N) {
                        r[i] = r[i] * rhs.lanes[i];
                    }
                    return Vec<int, N> { lanes = r };
                }
            }

            fn main(): void {
                let a = Vec<int, 3> { lanes = [1, 2, 3] };
                let b = Vec<int, 3> { lanes = [10, 20, 30] };
                let f = Vec<float32, 2> { lanes = [1.5f32, 2.0f32] };
                println(f"{a.add(b).lanes[2]} {a.mul(b).lanes[2]} {f.total()} {f.width()} {a.width()} {b.head()}");
            }
            """));
        Assert.Equal("33 90 3.5 2 3 10\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A call and a struct literal find the value: in an argument's generic type, in an
    /// inline array's type, and by counting an array literal's elements.</summary>
    [Fact]
    public void A_value_is_read_off_the_arguments()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            struct Vec<T, const N: int> {
                lanes: T[N],

                static fn of(items: T[N]): Vec<T, N> {
                    return Vec<T, N> { lanes = items };
                }

                fn width(): int {
                    return N;
                }
            }

            fn dot<const N: int>(a: Vec<float32, N>, b: Vec<float32, N>): float32 {
                var sum = 0.0f32;
                for (i in 0..N) {
                    sum += a.lanes[i] * b.lanes[i];
                }
                return sum;
            }

            fn count<T, const N: int>(items: T[N]): int {
                return N;
            }

            fn main(): void {
                let fixed: int[2] = [7, 8];
                let a = Vec.of([1, 2, 3]);
                let b = Vec { lanes = [1.0f32, 2.0f32] };
                let c = Vec { lanes = fixed };
                println(f"{dot(b, b)} {a.width()} {b.width()} {c.width()} {count(fixed)} {count([1, 2, 3, 4])}");
            }
            """));
        Assert.Equal("5.0 3 2 2 2 4\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>An inline array of a length the program writes nowhere compares, hashes, clones and
    /// shows: one block each covers every length.</summary>
    [Fact]
    public void Every_length_compares_and_shows()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.core { Equatable, Debug };

            const n = three();

            fn three(): int {
                return 3;
            }

            fn same<T :: Equatable, const N: int>(a: T[N], b: T[N]): bool {
                return a == b;
            }

            fn show<T :: Debug, const N: int>(a: T[N]): string {
                return a.debug();
            }

            fn main(): void {
                let grid: int[2][n] = [[1, 2], [3, 4], [5, 6]];
                var copy = grid.clone();
                copy[0][0] = 9;
                println(f"{same([1, 2, 3, 4, 5], [1, 2, 3, 4, 6])} {show([7, 8, 9, 10, 11, 12, 13])}");
                println(f"{grid} {copy:?} {grid == copy} {same(grid, grid)}");
            }
            """));
        Assert.Equal("false [7, 8, 9, 10, 11, 12, 13]\n[[1, 2], [3, 4], [5, 6]] [[9, 2], [3, 4], [5, 6]] false true\n",
            BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A value argument names a computed constant of another module, from a module that
    /// declares none, in a round of a 'comptime for' that is read again.</summary>
    [Fact]
    public void A_computed_constant_of_another_module_is_a_value_in_a_round()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.core { fields };
            import app.sizes { width };

            struct Ring<const N: int> {
                items: int[N],

                fn size(): int {
                    return N;
                }
            }

            struct S {
                x: int,

                fn loops(): void {
                    comptime for (f in fields<S>()) {
                        let v = this.[f];
                        let r: ?Ring<width> = null;
                        let q: ?Ring<3> = r;
                        let a = Ring<width> { items = [1, 2, 3] };
                        println(f"{f.name} {v} {a.size()}");
                    }
                }
            }

            fn main(): void {
                let s = S { x = 1 };
                s.loops();
            }
            """),
            ("src/sizes.lyr", "pub const width = three();\n\nfn three(): int {\n    return 3;\n}\n"));
        Assert.Equal("x 1 3\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_pointer_reaches_an_array_of_any_length()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.ffi;
            import std.io { println };

            extern "C" {
                fn strlen(s: *uint8): uint;
            }

            struct Ring<const N: int> {
                var items: int32[N],
            }

            fn bump<const N: int>(p: *mut Ring<N>): int32 {
                var sum = 0i32;
                unsafe {
                    for (i in 0..N) {
                        p.items[i] += 1i32;
                        sum += p.items[i];
                    }
                }
                return sum;
            }

            fn last<const N: int>(a: *int32[N]): int32 {
                unsafe {
                    return a[0][N - 1];
                }
            }

            fn length<const N: int>(bytes: uint8[N]): uint {
                return strlen(bytes);
            }

            fn main(): void {
                let rings: Ring<2>[] = [Ring<2> { items = [1i32, 2i32] }];
                var ring = Ring { items = [1i32, 2i32, 3i32] };
                let p: *mut Ring<2> = rings.asPtr();
                unsafe {
                    println(f"{bump(p)} {rings[0].items} {last(&ring.items)}");
                }
                let text: uint8[3] = [104u8, 105u8, 0u8];
                println(f"{length(text)}");
            }
            """));
        Assert.Equal("5 [2, 3] 3\n2\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>The array on the left is read before the call on the right writes it.</summary>
    [Fact]
    public void The_left_operand_is_the_array_it_was()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            struct Holder<const N: int> {
                var items: int[N],

                mut fn replace(with: int[N]): int[N] {
                    let old = this.items;
                    this.items = with;
                    return old;
                }
            }

            fn probe<const N: int>(start: int[N], other: int[N]): bool {
                var h = Holder<N> { items = start };
                let held = h.items == h.replace(other);
                return held && h.items == other;
            }

            fn main(): void {
                println(f"{probe([1, 2, 3], [9, 9, 9])}");
            }
            """));
        Assert.Equal("true\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A receiver without 'mut' is read before its argument writes the place.</summary>
    [Fact]
    public void The_receiver_is_the_array_it_was()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            struct Holder<const N: int> {
                var items: int[N],

                mut fn replace(with: int[N]): int[N] {
                    let old = this.items;
                    this.items = with;
                    return old;
                }
            }

            fn probe<const N: int>(start: int[N], other: int[N]): bool {
                var h = Holder<N> { items = start };
                let held = h.items.equals(h.replace(other));
                return held && h.items == other;
            }

            fn main(): void {
                println(f"{probe([1, 2, 3], [9, 9, 9])}");
            }
            """));
        Assert.Equal("true\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_named_argument_stands_at_its_parameter()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            struct Ring<T, const N: int> {
                items: T[N],

                fn size(): int {
                    return N;
                }
            }

            type Square<const N: int> = int[N];

            fn size<T, const N: int>(x: T): int {
                return N;
            }

            fn main(): void {
                println(f"{size<N = 8>(1)} {size<int, N = 4>(1)}");
                let a = Ring<int, N = 3> { items = [1, 2, 3] };
                let b: Ring<int, N = 3> = a;
                let c = Ring<N = 2> { items = [1, 2] };
                let e: Square<N = 2> = [7, 8];
                let f = size<int, N = 6>;
                println(f"{b.size()} {c.size()} {e} {f(0)}");
            }
            """));
        Assert.Equal("8 4\n3 2 [7, 8] 6\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    private const string Declarations = """
        struct Ring<const N: int> {
            items: int[N],
        }

        struct Box<T> {
            value: T,
        }

        fn width<const N: int>(): int {
            return N;
        }


        """;

    [Theory]
    [InlineData("let a: ?Ring<int> = null;", "'N' is a value parameter")]
    [InlineData("let a: ?Box<3> = null;", "'T' is a type parameter")]
    [InlineData("let a: ?Ring<0> = null;", "it cannot be 0")]
    [InlineData("let a = width<int>();", "'N' is a value parameter")]
    [InlineData("let a = width<M = 1>();", "'width' has no value parameter 'M'")]
    [InlineData("let a = width<N = 1, N = 2>();", "the value of 'N' is given twice")]
    [InlineData("let a = width<N = 1, 2>();", "an argument without a name stands before the named ones")]
    [InlineData("let a: ?Box<T = int> = null;", "declares no associated type 'T'")]
    [InlineData("let a: N = 1;", "unresolved type 'N'")]
    [InlineData("let limit = 4;\n    let a = width<limit>();", "'limit' is no 'const'")]
    [InlineData("let a: ?Ring<4> = null;\n    let b: ?Ring<5> = a;", "cannot assign")]
    [InlineData("let a = Ring { items = [1, 2] };\n    let b: ?Ring<3> = a;", "cannot assign")]
    public void A_wrong_argument_is_said(string statement, string expected) =>
        Says(Declarations + "fn main(): void {\n    " + statement + "\n}\n", expected);

    [Theory]
    [InlineData("struct S<const N: uint8> {\n}", "a value parameter is an 'int'")]
    [InlineData("struct S<const N: int :: [Equatable]> {\n}", "no constraint and no default yet")]
    [InlineData("fn f<const N: int>(x: N): void {\n}", "is a value parameter, no type")]
    public void A_wrong_parameter_is_said(string declaration, string expected) =>
        Says(declaration + "\n\nfn main(): void {\n}\n", expected);

    // the value is no length, however far it is handed on and in whichever order the declarations are written
    [Theory]
    [InlineData("fn main(): void {\n    let n = early<0>();\n}\n\nfn early<const N: int>(): int {\n    let a: ?int[N] = null;\n    return N;\n}\n", "main.lyr:2:19", "it cannot be 0")]
    [InlineData("fn early<const N: int>(): int {\n    let a: ?int[N] = null;\n    return N;\n}\n\nfn main(): void {\n    let n = early<0>();\n}\n", "main.lyr:7:19", "it cannot be 0")]
    [InlineData("fn main(): void {\n    let n = outer<0>();\n}\n\nfn outer<const M: int>(): int {\n    return inner<M>();\n}\n\nfn inner<const N: int>(): int {\n    let r: ?Ring<N> = null;\n    return N;\n}\n\nstruct Ring<const K: int> {\n    items: int[K],\n}\n", "main.lyr:2:19", "it cannot be 0")]
    [InlineData("const big = 5000000000;\n\nfn main(): void {\n    let n = outer<big>();\n}\n\nfn outer<const M: int>(): int {\n    return inner<M>();\n}\n\nfn inner<const N: int>(): int {\n    let a: ?int[N] = null;\n    return N;\n}\n", "main.lyr:4:19", "it cannot be 5000000000")]
    [InlineData("struct Outer<const M: int> {\n    inner: ?Ring<M>,\n}\n\nstruct Ring<const K: int> {\n    items: int[K],\n}\n\nfn main(): void {\n    let o: ?Outer<0> = null;\n}\n", "main.lyr:10:19", "it cannot be 0")]
    public void A_value_that_is_no_length_is_said_where_it_is_written(string main, string at, string expected)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 1, $"exit {exit}\n{error}");
        Assert.DoesNotContain("LYR-ICE", error);
        Assert.Contains("LYR-SEM0245", error);
        Assert.Contains(at, error);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void A_value_handed_on_to_a_length_in_another_module_is_said() =>
        Says(("src/main.lyr", "import app.deep { outer };\n\nfn main(): void {\n    let n = outer<0>();\n}\n"),
            ("src/deep.lyr", "pub fn outer<const M: int>(): int {\n    return inner<M>();\n}\n\nfn inner<const N: int>(): int {\n    let a: ?int[N] = null;\n    return N;\n}\n"),
            "it cannot be 0");

    [Fact]
    public void A_value_that_is_no_length_of_anything_may_be_zero()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr",
            "import std.io { println };\n\nfn main(): void {\n    println(f\"{count<0>()}\");\n}\n\nfn count<const N: int>(): int {\n    return N;\n}\n"));
        Assert.Equal("0\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_repetition_takes_a_count_that_is_fixed_when_compiling()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/sizes.lyr", "pub const side = 2;\npub const wide = two();\n\nfn two(): int {\n    return 2;\n}\n\npub struct S {\n    pub const n = 3;\n}\n"),
            ("src/main.lyr", """
            import std.io { println };
            import app.sizes;
            import app.sizes { side, wide, S };

            const depth = 4;

            struct Grid {
                cells: int[4],
            }

            fn fill<const N: int>(x: int): int[N] {
                return [x] * N;
            }

            fn main(): void {
                const two = 2;
                var a: int[4] = [1] * depth;
                var b: int[depth] = [2] * (two * two);
                let c: int[2] = [3] * side;
                let d: int[3] = [4] * S.n;
                let e: int[2] = [5] * sizes.side;
                let f: int[2] = [6] * wide;
                let g = Grid { cells = [7] * depth };
                let h: int[] = [8] * depth;
                println(f"{a} {b} {c} {d} {e} {f} {g.cells} {h} {fill<3>(9)}");
            }

            """));
        Assert.Equal("[1, 1, 1, 1] [2, 2, 2, 2] [3, 3] [4, 4, 4] [5, 5] [6, 6] [7, 7, 7, 7] [8, 8, 8, 8] [9, 9, 9]\n",
            BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Theory]
    [InlineData("fn f<const N: int, const M: int>(x: int): int[N] {\n    return [x] * M;\n}\n", "holds N elements; the repetition makes M")]
    [InlineData("fn f<const N: int>(): int[N] {\n    return [0] * 4;\n}\n", "holds N elements; the repetition makes 4")]
    [InlineData("const depth = 4;\n\nfn f(): void {\n    let a: int[3] = [0] * depth;\n}\n", "holds 3 elements; the repetition makes 4")]
    [InlineData("fn f(n: int): void {\n    let a: int[4] = [0] * n;\n}\n", "cannot assign 'int[]' to 'int[4]'")]
    [InlineData("const c: uint8 = 200;\n\nfn f(): void {\n    let a: int[400] = [0] * (c + c);\n}\n", "arithmetic overflow in 'uint8'")]
    [InlineData("const c: int8 = 100;\n\nfn f(): void {\n    let a: int[2] = [0] * ((c + c) / c);\n}\n", "arithmetic overflow in 'int8'")]
    public void A_repetition_of_another_length_is_refused(string declaration, string expected)
        => Says(declaration + "\nfn main(): void {}\n", expected);

    private static void Says((string, string) main, (string, string) lib, string expected)
    {
        var dir = Package(("lyric.toml", AppManifest), main, lib);
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 1, $"exit {exit}\n{error}");
        Assert.DoesNotContain("LYR-ICE", error);
        Assert.Contains(expected, error);
    }

    private static void Says(string main, string expected)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.True(exit == 1, $"exit {exit}\n{error}");
        Assert.DoesNotContain("LYR-ICE", error);
        Assert.Contains(expected, error);
    }
}
