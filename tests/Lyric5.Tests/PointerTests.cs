using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The raw pointer types <c>*T</c>, <c>*mut T</c> and <c>?*T</c>, with C as the oracle: it reads
/// what Lyric writes and Lyric reads what it wrote, in a struct's fields, in an array's elements
/// and through a pointer to a pointer. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class PointerTests
{
    private const string Manifest = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string C = """
        #include <stddef.h>
        #include <stdint.h>
        static int64_t cells[4] = { 10, 20, 30, 40 };
        static int64_t *slot = &cells[2];
        int64_t *cells_mut(void) { return cells; }
        const int64_t *cells_const(void) { return cells; }
        int64_t **slot_at(void) { return &slot; }
        int64_t *nothing(void) { return NULL; }
        int64_t sum2(const int64_t *a, const int64_t *b) { return *a + *b; }
        int64_t read_void(const void *p) { return *(const int64_t *)p; }
        int64_t deref2(const int64_t *const *pp) { return **pp; }
        int64_t or_minus(const int64_t *p) { return p ? *p : -1; }
        void bump(int64_t *p) { *p += 1; }

        typedef struct { const int32_t *ro; int32_t *rw; int32_t *const *pp; int32_t n; } S;
        static int32_t a = 5, b = 6;
        static int32_t *pa = &a;
        S make(void) { S s = { &a, &b, &pa, 3 }; return s; }
        int32_t use(S s) { return *s.ro * 100 + *s.rw * 10 + **s.pp + s.n * 1000; }
        int32_t *both(void) { return &b; }

        """;

    private static string Program(string lyric) => Package(
        ("lyric.toml", Manifest), ("native/pointers.c", C), ("src/main.lyr", lyric));

    [Fact]
    public void Pointers_cross_to_c_and_back_and_widen_to_reading_and_to_void()
    {
        var dir = Program("""
            import std.io { println };

            extern "C" {
                fn cells_mut(): *mut int;
                fn cells_const(): *int;
                fn slot_at(): *mut *mut int;
                fn nothing(): ?*mut int;
                fn sum2(a: *int, b: *int): int;
                fn read_void(p: *void): int;
                fn deref2(pp: **int): int;
                fn or_minus(p: ?*int): int;
                fn bump(p: *mut int): void;
            }

            fn main(): void {
                let m = cells_mut();
                let c: *int = m;
                bump(m);
                let pp = slot_at();
                let all: *void = m;
                let none = nothing();
                let reading: ?*int = none;
                println(f"{sum2(m, c)} {sum2(c, cells_const())} {read_void(m)} {read_void(c)}");
                println(f"{or_minus(none)} {or_minus(reading)} {or_minus(m)} {m == cells_mut()}");
                unsafe {
                    println(f"{c.read()} {c.offset(1).read()} {pp.read().read()} {deref2(pp.cast<*int>())}");
                    pp.read().write(77);
                    println(f"{deref2(pp.cast<*int>())} {all.cast<int>().read()}");
                    let back = c as *mut int;
                    back.write(5);
                    let some: ?*int = c;
                    println(f"{sum2(c, c)} {or_minus(reading as ?*mut int)} {or_minus(some as ?*mut int)}");
                }
            }

            """);
        Assert.Equal("22 22 11 11\n-1 -1 11 true\n11 20 30 30\n77 11\n10 -1 5\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void Pointers_stand_in_struct_fields_arrays_and_generic_types()
    {
        var dir = Program("""
            import std.io { println };
            import std.ffi { Ptr, alloc, free };

            @Layout(C)
            struct S { ro: *int32, var rw: *mut int32, pp: *(*mut int32), n: int32 }

            extern "C" {
                fn make(): S;
                fn use(s: S): int32;
                fn both(): Ptr<int32>;
            }

            struct Holder<T> { at: T }

            fn first<T>(p: *T): T {
                unsafe { return p.read(); }
            }

            fn pick<T>(x: T): T { return x; }

            fn main(): void {
                var s = make();
                s.rw = both();
                let h = Holder<*int32> { at = s.ro };
                let list = List<*int32>.new();
                list.push(s.ro);
                list.push(s.rw);
                let array: (*int32)[] = [s.ro, s.rw];
                let m: *mut int32 = both();
                let n: ?*mut int32 = m;
                let o: ?*int32 = n;
                let seen = Map<*int32, int>.new();
                seen.insert(m, 1);
                unsafe {
                    let one = alloc<int32>(2);
                    let ro: *int32 = one;
                    println(f"{use(s)} {first<int32>(s.ro)} {first(s.ro)} {first(m)} {pick(m).read()}");
                    println(f"{h.at.read()} {list[1].read()} {array[0].read()} {o!.read()} {m == both()} {seen.get(m) ?? 0} {ro.read()}");
                    free(one);
                }
            }

            """);
        Assert.Equal("3565 5 5 6 6\n5 6 5 6 true 1 0\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    private const string Places = """
        #include <stdint.h>
        typedef struct { int32_t x; int32_t y; } Q;
        typedef struct P { int32_t x; int32_t y; Q q; int32_t a[3]; int32_t offset; int32_t (*twice)(int32_t); struct P *next; } P;
        static int32_t tw(int32_t v) { return 2 * v; }
        static P ps[3] = {{1,2,{10,11},{7,8,9},100,tw,0},{3,4,{12,13},{4,5,6},101,tw,0},{5,6,{14,15},{1,2,3},102,tw,0}};
        static int32_t ns[4] = {10,20,30,40};
        P *points(void) { ps[0].next = &ps[1]; return ps; }
        P *mid(void) { return &ps[1]; }
        int32_t *numbers(void) { return ns; }
        int64_t sum(void) { int64_t s = 0; for (int i = 0; i < 3; i++) s = s * 1000 + ps[i].x + ps[i].q.y + ps[i].a[1] + ps[i].offset; return s; }
        int64_t nsum(void) { return ns[0] * 1000000 + ns[1] * 10000 + ns[2] * 100 + ns[3]; }

        """;

    /// <summary>'p[i]' and 'p.x' are places where the memory lies: C sums what Lyric wrote into
    /// an element and a field of it, a copy taken out stays one, and a field that is a function
    /// pointer is called.</summary>
    [Fact]
    public void An_element_and_a_field_through_a_pointer_are_the_memory_itself()
    {
        var dir = Package(("lyric.toml", Manifest), ("native/places.c", Places), ("src/main.lyr", """
            import std.io { println };

            @Layout(C)
            struct Q { var x: int32, var y: int32 }

            @Layout(C)
            struct P { var x: int32, var y: int32, var q: Q, var a: int32[3], var offset: int32, var twice: extern "C" fn(int32) -> int32, var next: ?*mut P }

            extern "C" {
                fn points(): *mut P;
                fn mid(): *P;
                fn numbers(): *mut int32;
                fn sum(): int;
                fn nsum(): int;
            }

            fn at<T>(p: *T, i: int): T {
                unsafe { return p[i]; }
            }

            fn set<T>(p: *mut T, i: int, v: T): void {
                unsafe { p[i] = v; }
            }

            fn bump(&n: int32): void { n += 1i32; }

            fn main(): void {
                let p = points();
                let m = mid();
                let n = numbers();
                println(f"{sum()} {nsum()}");
                unsafe {
                    println(f"{p.x} {p[1].y} {p[2].q.x} {p.a[2]} {p[0].offset} {m[-1].x} {m.q.y} {m[1].x}");
                    p.x = 50i32;
                    p[1].q.y += 7i32;
                    p[2].a[1] = 60i32;
                    p[0].offset++;
                    p.q = Q { x = 1i32, y = 2i32 };
                    var copy = p[1];
                    copy.x = 999i32;
                    println(f"{copy.x} {p[1].x} {p.twice(21i32)} {p[0].twice(4i32)}");
                    if (let next = p.next) {
                        next.y = 44i32;
                        println(f"{next.x} {p[1].y}");
                    }
                    n[0] = 11i32;
                    n[1] += 2i32;
                    n[2]++;
                    n[3] = n[0] + n[1];
                    bump(&n[0]);
                    bump(&p[2].x);
                    set(n, 2, at(n, 2) * 2i32);
                    let back: *int32 = n;
                    println(f"{back[0]} {at(m, 0).x} {p.offset(1).x}");
                }
                println(f"{sum()} {nsum()}");
            }

            """));
        Assert.Equal(
            "120122124 10203040\n1 4 14 9 100 1 13 5\n999 3 42 8\n3 44\n12 3 3\n161129183 12226233\n",
            BuildAndRun(dir, "app", "build", "-C", dir));
    }

    private const string Addresses = """
        #include <stdarg.h>
        #include <stdint.h>
        typedef struct { int32_t x; int32_t y; } P;
        void set(int32_t *out) { *out = 41; }
        int32_t get(const int32_t *in) { return *in + 1; }
        void swap_p(P *p) { int32_t t = p->x; p->x = p->y; p->y = t; }
        int32_t sum_p(const P *p) { return p->x + p->y; }
        void maybe(int32_t *out) { if (out) *out += 100; }
        void fill(void *out) { *(int32_t *)out = 7; }
        void chain(int32_t **pp) { **pp += 1000; }
        int32_t first(const uint8_t *b) { return b[0]; }

        """;

    /// <summary>'&amp;x' is the address of 'x': C reads and writes a local, a parameter, a field, an
    /// element, a module binding — a constant one too — without an 'unsafe' block, and Lyric takes
    /// it as a pointer within one.</summary>
    [Fact]
    public void The_address_of_a_place_reaches_c_and_is_a_pointer()
    {
        var dir = Package(("lyric.toml", Manifest), ("native/addresses.c", Addresses), ("src/main.lyr", """
            import std.io { println };

            @Layout(C)
            struct P { var x: int32, var y: int32 }

            struct Box { var p: P, var n: int32 }

            class Obj { var n: int32 = 3i32, fixed: int32 = 8i32 }

            extern "C" {
                fn set(out: *mut int32): void;
                fn get(input: *int32): int32;
                fn swap_p(p: *mut P): void;
                fn sum_p(p: *P): int32;
                fn maybe(out: ?*mut int32): void;
                fn fill(out: *mut void): void;
                fn chain(pp: *mut *mut int32): void;
                fn first(b: *uint8): int32;
            }

            var global: int32 = 1i32;
            let fixed: int32 = 5i32;

            fn twice(p: *mut int32): void {
                unsafe { p[0] *= 2i32; }
            }

            fn peek<T>(p: *T): T {
                unsafe { return p[0]; }
            }

            fn read(p: *int32): int32 { return get(p); }

            fn main(): void {
                var a: int32 = 0i32;
                let b: int32 = 10i32;
                var p = P { x = 1i32, y = 2i32 };
                let q = P { x = 3i32, y = 4i32 };
                var box = Box { p = P { x = 5i32, y = 6i32 }, n = 0i32 };
                let obj = Obj {};
                let xs: int32[] = [1i32, 2i32];
                var bytes: uint8[4] = [9u8, 8u8, 7u8, 6u8];

                set(&a);
                set(&box.n);
                set(&xs[1]);
                set(&global);
                println(f"{a} {box.n} {xs[1]} {global} {get(&a)} {get(&b)} {get(&fixed)} {get(&obj.fixed)}");
                swap_p(&p);
                swap_p(&box.p);
                set(&obj.n);
                println(f"{p.x} {p.y} {box.p.x} {box.p.y} {obj.n} {sum_p(&q)} {sum_p(&p)}");
                maybe(&a);
                fill(&box.n);
                println(f"{a} {box.n} {first(&bytes[0])}");

                var copy = q;
                unsafe {
                    let w: *mut int32 = &a;
                    let r: *int32 = &b;
                    var slot: ?*mut int32 = &a;
                    slot = &box.n;
                    let h = Holder { at = &global };
                    w[0] += 1i32;
                    twice(&a);
                    h.at[0] += 1i32;
                    var target: *mut int32 = &a;
                    chain(&target);
                    let ps: *mut P = &copy;
                    ps.x = 30i32;
                    println(f"{a} {r[0]} {global} {peek(&b)} {copy.x} {read(&a)} {peek(&a)}");
                }
            }

            struct Holder { at: *mut int32 }

            """));
        Assert.Equal("41 41 41 41 42 11 6 9\n2 1 6 5 41 7 3\n141 7 9\n1284 10 42 10 30 1285 1284\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    private const string Views = """
        #include <stddef.h>
        #include <stdint.h>
        int64_t sum(const int32_t *p, int64_t n) { int64_t s = 0; for (int64_t i = 0; i < n; i++) s = s * 10 + p[i]; return s; }
        void twice(int32_t *p, int64_t n) { for (int64_t i = 0; i < n; i++) p[i] *= 2; }
        int64_t usable(const int32_t *p) { return p != NULL && ((uintptr_t)p % _Alignof(int32_t)) == 0; }
        int64_t usable64(const int64_t *p) { return p != NULL && ((uintptr_t)p % _Alignof(int64_t)) == 0; }
        int64_t maybe(const int32_t *p) { return p ? 1 : 0; }
        int64_t nothing(const void *p) { return p != NULL; }
        int64_t bytes(const uint8_t *p, int64_t n) { int64_t s = 0; for (int64_t i = 0; i < n; i++) s += p[i]; return s; }
        void put(void *p) { *(uint8_t *)p = 65; }
        typedef int64_t (*summer)(const int32_t *, int64_t);
        summer give(void) { return sum; }

        """;

    /// <summary>An array or a view stands where a C function takes a pointer: C reads and writes
    /// its elements, an inline array where it lies, and an empty one is an aligned address, never
    /// null.</summary>
    [Fact]
    public void Arrays_and_views_reach_c_as_a_pointer_to_their_first_element()
    {
        var dir = Package(("lyric.toml", Manifest), ("native/views.c", Views), ("src/main.lyr", """
            import std.io { println };

            extern "C" {
                fn sum(p: *int32, n: int): int;
                fn twice(p: *mut int32, n: int): void;
                fn usable(p: *int32): int;
                fn usable64(p: *int): int;
                fn maybe(p: ?*int32): int;
                fn nothing(p: *void): int;
                fn bytes(p: *uint8, n: int): int;
                fn put(p: *mut void): void;
                fn give(): extern "C" fn(*int32, int) -> int;
            }

            struct Holder { var four: int32[4], var none: Slice<int32> }

            fn main(): void {
                var xs: int32[] = [1i32, 2i32, 3i32];
                var stack: int32[3] = [4i32, 5i32, 6i32];
                let fixed: int32[2] = [7i32, 8i32];
                var h = Holder { four = [1i32, 1i32, 1i32, 2i32], none = [] };
                let part: Slice<int32> = xs[1..];
                println(f"{sum(xs, xs.length())} {sum(part, part.length())} {sum(stack, 3)} {sum(fixed, 2)} {sum(h.four, 4)}");
                twice(xs, 3);
                twice(part, 1);
                twice(stack, 3);
                twice(h.four, 4);
                println(f"{sum(xs, 3)} {sum(stack, 3)} {sum(h.four, 4)} {give()(xs, 3)}");
                let empty: int32[] = [];
                let wide: int[] = [];
                let end: Slice<int32> = xs[3..];
                let listed = List<int32>.new();
                println(f"{usable(empty)} {usable(end)} {usable(xs[1..1])} {usable(h.none)} {usable(listed.asSlice())} {usable64(wide)}");
                println(f"{maybe(empty)} {maybe(end)} {maybe(null)} {nothing(empty)} {nothing(xs)}");
                var text: uint8[] = [1u8, 2u8, 3u8];
                let s = "hi";
                println(f"{bytes(text, 3)} {bytes(s[0..], 2)}");
                put(text);
                println(f"{bytes(text, 3)}");
            }

            """));
        Assert.Equal("123 23 456 78 1112\n286 912 2224 286\n1 1 1 1 1 1\n1 1 0 1 1\n6 209\n70\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>An array nothing but the C call holds stays while a callback allocates and the
    /// collector runs: C counts the collections itself, and reads the elements afterwards.</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void An_array_only_the_c_call_holds_survives_a_collection_in_its_callback(string profile)
    {
        var dir = Package(("lyric.toml", Manifest), ("native/kept.c", """
            #include <stddef.h>
            #include <stdint.h>
            size_t lyr_gc_collections(void);
            int64_t kept(const int64_t *xs, int64_t n, void (*churn)(void), int64_t *collected) {
                size_t before = lyr_gc_collections();
                churn();
                *collected = lyr_gc_collections() > before;
                int64_t sum = 0;
                for (int64_t i = 0; i < n; i++) sum += xs[i];
                return sum;
            }
            """), ("src/main.lyr", """
            import std.io { println };

            extern "C" fn kept(xs: *int, n: int, churn: extern "C" fn() -> void, collected: *mut int): int;

            var last: int[] = [];

            fn churn(): void {
                for (i in 0..20000) {
                    last = [-1] * 1000;
                }
            }

            fn ones(): int[] {
                return [7] * 1000;
            }

            fn main(): void {
                var collected = 0;
                let sum = kept(ones(), 1000, churn, &collected);
                println(f"{sum} {collected}");
            }
            """));
        try
        {
            var (exit, _, error) = profile == "release" ? Run("build", "-C", dir, "--release") : Run("build", "-C", dir);
            Assert.True(exit == 0, error);
            var host = Lyric5.Toolchain.Target.Host;
            var ran = Lyric5.Toolchain.ProcessRunner.Run(
                Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
            Assert.True(ran.ExitCode == 0, ran.Stderr);
            Assert.Equal("7000 1", ran.Stdout.Trim());
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The operators of a type of one's own work on the memory behind a pointer: a
    /// index of an assigned element is evaluated once, and a scalar on the
    /// left asks the scalar's block.</summary>
    [Fact]
    public void Operators_of_an_own_type_work_through_a_pointer()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.core { Add, Mul };

            @Layout(C)
            struct V :: Add<int> {
                var x: int,
                type Out = V;
                fn add(rhs: int): V { return V { x = this.x + rhs }; }
            }

            extend int :: Add<V> & Mul<V> {
                type Out = V;
                fn add(rhs: V): V { return V { x = this * 100 + rhs.x }; }
                fn mul(rhs: V): V { return V { x = this * rhs.x }; }
            }

            @Layout(C)
            struct Holder { var v: V }

            var calls = 0;

            fn second(): int { calls += 1; return 1; }

            fn main(): void {
                let items = [V { x = 1 }, V { x = 2 }];
                var holder = Holder { v = V { x = 5 } };
                unsafe {
                    let p: *mut V = &items[0];
                    p[0] = p[0] + 10;
                    p[second()] = p[1] + 20;
                    p.x += 1;
                    let h: *mut Holder = &holder;
                    h.v = h.v + 3;
                    let r: *V = p;
                    println(f"{(3 + p[0]).x} {(2 * r[1]).x} {(r[0] + 4).x} {2 * p.x}");
                }
                println(f"{items[0].x} {items[1].x} {holder.v.x} {calls}");
            }
            """));
        Assert.Equal("312 44 16 24\n12 22 8 1\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A view without storage would hand C a null pointer. No program makes one today, so
    /// C cannot be asked; the guard is read off the C that is written.</summary>
    [Fact]
    public void The_address_of_a_view_is_guarded_against_null()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            extern "C" fn take(p: *int32): void;

            fn main(): void {
                let none: int32[] = [];
                take(none);
            }
            """));
        var (exit, output, error) = Run("build", "-C", dir, "--emit", "c");
        Assert.True(exit == 0, error);
        Assert.Contains("lyr_empty", output);
    }

    [Theory]
    [InlineData("fn f(p: *int): void { let q: *mut int = p; }", "LYR-SEM0001]: cannot assign '*int' to '*mut int'")]
    [InlineData("extern \"C\" fn take(p: *mut void): void;\nfn f(p: *int): void { take(p); }", "LYR-SEM0001]: cannot assign '*int' to '*mut void'")]
    [InlineData("fn f(p: *mut int): void { let q: *uint = p; }", "LYR-SEM0001]: cannot assign '*mut int' to '*uint'")]
    [InlineData("fn f(p: *int): void { unsafe { p.write(1); } }", "LYR-SEM0012]: '*T' has no member 'write'")]
    [InlineData("fn f(p: *int): int { return p.read(); }", "LYR-SEM0233]: '*T.read' holds to what the compiler cannot see")]
    [InlineData("fn f(p: *mut string): void { unsafe { let s = p.read(); } }", "LYR-SEM0099]: 'Ptr.read' moves a 'string'")]
    [InlineData("extern \"C\" fn f(p: *string): void;\nfn g(p: *string): void { unsafe { let s = p.read(); } }", "LYR-SEM0099]: '*T.read' moves a 'string'")]
    [InlineData("fn f(p: *int): void { let q = p as *mut int; }", "LYR-SEM0233]: 'as *mut int' lets memory be written")]
    [InlineData("fn f(p: *int): void { let v: *void = p; let q: *mut void = v; }", "LYR-SEM0001]: cannot assign '*void' to '*mut void'")]
    [InlineData("fn f(p: *void): void { unsafe { let q = p as *mut int; } }", "LYR-SEM0006]: cannot cast '*void' to '*mut int' — 'as' only makes")]
    [InlineData("fn f(p: *int): void { let v: *void = p; unsafe { v.cast<int>().write(1); } }", "LYR-SEM0012]: '*T' has no member 'write'")]
    [InlineData("fn f(p: *int): void { unsafe { p[0] = 1; } }", "LYR-SEM0019]: cannot assign to this target — '*int' only reads")]
    [InlineData("@Layout(C)\nstruct S { var x: int }\nfn f(p: *S): void { unsafe { p.x = 1; } }", "LYR-SEM0019]: cannot assign to this target — '*S' only reads")]
    [InlineData("@Layout(C)\nstruct S { x: int }\nfn f(p: *mut S): void { unsafe { p.x = 1; } }", "LYR-SEM0019]: cannot assign to this target — field 'x' of 'S' is not declared 'var'")]
    [InlineData("fn f(p: *int): int { return p[0]; }", "LYR-SEM0233]: '[…]' of '*int' holds to")]
    [InlineData("@Layout(C)\nstruct S { x: int }\nfn f(p: *S): int { return p.x; }", "LYR-SEM0233]: '.x' of '*S' holds to")]
    [InlineData("fn f(p: *void): void { unsafe { let v = p[0]; } }", "LYR-SEM0007]: '*void' points at nothing in particular")]
    [InlineData("fn f(p: *string): void { unsafe { let v = p[0]; } }", "LYR-SEM0099]: '[…]' of '*string' reaches into a 'string'")]
    [InlineData("fn s<T>(p: *T): void { unsafe { let v = p[0]; } }\nfn f(p: *string): void { s(p); }", "LYR-SEM0099]: 's<string>' is asked for here, and 'p[i]' moves a 'string'")]
    [InlineData("@Layout(C)\nstruct S { var x: int }\nextend S { mut fn grow(): void { this.x += 1; } }\nfn f(p: *S): void { unsafe { p[0].grow(); } }", "LYR-SEM0019]: cannot call 'mut fn grow' on this receiver — '*S' only reads")]
    [InlineData("@Layout(C)\nstruct S { var x: int }\nfn g(&x: int): void {}\nfn f(p: *S): void { unsafe { g(&p[0].x); } }", "LYR-SEM0156]")]
    [InlineData("@Layout(C)\nstruct S { offset: int }\nfn f(p: *S): void { unsafe { let n: int = p.offset; } }", "LYR-SEM0001]: cannot assign 'fn(int) -> *S' to 'int'")]
    [InlineData("@Layout(C)\nstruct S { var offset: int }\nfn f(p: *mut S): void { unsafe { p.offset = 1; } }", "LYR-SEM0019]: cannot assign to this target — 'offset' of '*mut S' is the pointer's own method")]
    [InlineData("@Layout(C)\nstruct S { x: int }\nfn f(p: ?*S): void { unsafe { let n = p?.x; } }", "LYR-SEM0012]: '?.' does not reach a field through a pointer")]
    [InlineData("extern \"C\" fn set(out: *mut int): void;\nfn f(): void { let x = 0; set(&x); }", "LYR-SEM0156]: '&' gives a '*mut int' here, which writes")]
    [InlineData("extern \"C\" fn set(out: *mut int): void;\nfn make(): int { return 1; }\nfn f(): void { set(&make()); }", "LYR-SEM0156]")]
    [InlineData("fn take(p: *mut int): void {}\nfn f(): void { var x = 0; take(&x); }", "LYR-SEM0233]: an address a Lyric function takes")]
    [InlineData("fn f(): void { var x = 0; let q = &x; }", "LYR-PAR0054]: '&' stands here as a value")]
    [InlineData("fn f(): void { var x = 0; unsafe { let q = &x; } }", "LYR-PAR0054]: '&' gives an address only where a pointer type is expected")]
    [InlineData("extern \"C\" fn log(fmt: *uint8, ...): void;\nfn f(fmt: *uint8): void { var x = 0; log(fmt, &x); }", "LYR-SEM0157]: '&' gives an address only where a parameter is a pointer")]
    [InlineData("fn f(): void { var s = \"a\"; unsafe { let q: *string = &s; } }", "LYR-SEM0099]: '&' gives the address of a 'string'")]
    [InlineData("extern \"C\" fn take(p: *mut uint8): void;\nfn f(): void { let x: uint8[2] = [0u8, 0u8]; take(x); }", "LYR-SEM0156]: 'uint8[2]' is handed to a '*mut'")]
    [InlineData("extern \"C\" fn take(p: *mut uint8): void;\nfn f(s: string): void { take(s[0..]); }", "LYR-SEM0001]: cannot assign 'StringView' to '*mut uint8'")]
    [InlineData("extern \"C\" fn take(p: *int64): void;\nfn f(xs: int32[]): void { take(xs); }", "LYR-SEM0001]: cannot assign 'int32[]' to '*int")]
    [InlineData("fn take(p: *uint8): void {}\nfn f(xs: uint8[]): void { take(xs); }", "LYR-SEM0001]: cannot assign 'uint8[]' to '*uint8'")]
    [InlineData("extern \"C\" fn take(p: *string): void;\nfn f(xs: string[]): void { take(xs); }", "LYR-SEM0099]: 'string[]' hands C its elements")]
    [InlineData("extern \"C\" fn take(p: *void): void;\nfn g<T>(xs: T[]): void { take(xs); }\nfn f(): void { g<string>([\"a\"]); }", "LYR-SEM0099]: 'g<string>' is asked for here")]
    [InlineData("extern \"C\" fn take(p: *void): void;\nfn g<T>(xs: Slice<T>): void { take(xs); }\nfn f(): void { g<string>([\"a\"][0..]); }", "LYR-SEM0099]: 'g<string>' is asked for here")]
    [InlineData("extern \"C\" fn take(p: *void): void;\nfn g<T>(x: T): void { let two: T[2] = [x, x]; take(two); }\nfn f(): void { g<string>(\"a\"); }", "LYR-SEM0099]: 'g<string>' is asked for here")]
    [InlineData("extern \"C\" fn hook(): extern \"C\" fn(*void) -> void;\nfn g<T>(xs: T[]): void { hook()(xs); }\nfn f(): void { g<string>([\"a\"]); }", "LYR-SEM0099]: 'g<string>' is asked for here")]
    [InlineData("extern \"C\" fn take(p: *int): void;\nconst limit: int = 4;\nfn f(): void { take(&limit); }", "LYR-SEM0156]: '&' gives no address of this")]
    [InlineData("extern \"C\" fn take(p: *mut int32): void;\nconst xs: int32[] = [1i32];\nfn f(): void { take(xs); }", "LYR-SEM0156]: 'int32[]' is handed to a '*mut'")]
    [InlineData("extern \"C\" fn take(p: *mut int32): void;\nconst xs: int32[] = [1i32];\nfn f(): void { take(xs[0..]); }", "LYR-SEM0156]: 'Slice<int32>' is handed to a '*mut'")]
    [InlineData("extern \"C\" fn take(p: *mut int32): void;\nstruct H { var a: int32[] }\nconst held: H = H { a = [1i32] };\nfn f(): void { take(held.a); }", "LYR-SEM0156]: 'int32[]' is handed to a '*mut'")]
    [InlineData("struct N { text: string }\nstruct D { inner: (int, ?N) }\nfn f(p: *D): void { unsafe { let v = p[0]; } }", "LYR-SEM0099]: '[…]' of '*D' reaches into a 'D', which raw memory does not hold — its 'inner.1.text' is a 'string'")]
    [InlineData("enum E { None, Some(int[]) }\nfn f(p: *mut E): void { unsafe { p.write(E.None); } }", "LYR-SEM0099]: 'Ptr.write' moves a 'E', which raw memory does not hold — its 'Some.0' is a 'int[]'")]
    public void What_a_pointer_may_not_do_is_refused(string declarations, string why)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", declarations + "\n\nfn main(): void {\n}\n"));
        var (exit, _, error) = Run("build", "-C", dir, "--emit", "ir");
        Assert.Equal(1, exit);
        Assert.Contains("error[" + why, error);
    }

    /// <summary>Raw memory holds every value that refers to nothing the collector manages, in the
    /// compiler's own layout: an enum with a payload, a struct, a tuple and an optional in one,
    /// read, written, indexed, stepped to and handed through a type parameter, each
    /// <c>sizeOf</c> apart.</summary>
    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void Raw_memory_holds_what_refers_to_nothing_managed(string profile)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { sizeOf };
            import std.ffi { alloc, free };
            import std.io { println };

            enum Kind { Idle, Busy(int), Named { code: uint8, size: uint16 } }
            struct Plain { var a: uint8, var b: uint16 }
            struct State { var kind: Kind, mark: ?uint16, pair: (int8, float), buf: uint8[3], inner: Plain }

            fn put<T>(p: *mut T, v: T): void {
                unsafe { p[0] = v; }
            }

            fn show(s: State): void {
                let kind = match (s.kind) {
                    Kind.Idle => "idle",
                    Kind.Busy(n) => f"busy {n}",
                    Kind.Named { code, size } => f"named {code} {size}",
                };
                println(f"{kind} {s.mark ?? 0} {s.pair.0} {s.buf[2]} {s.inner.a} {s.inner.b}");
            }

            fn main(): void {
                let xs = [Plain { a = 1, b = 2 }, Plain { a = 3, b = 4 }, Plain { a = 5, b = 6 }];
                let p: *mut Plain = xs.asPtr();
                unsafe {
                    p[1].b = 40;
                    p.offset(2).write(Plain { a = 7, b = 8 });
                    println(f"{p[1].a} {p[1].b} {p.offset(2).read().a} {xs[2].b}");
                }
                let states: State[] = [
                    State { kind = Kind.Idle, mark = null, pair = (1, 1.5), buf = [1, 2, 3], inner = Plain { a = 1, b = 1 } },
                    State { kind = Kind.Busy(9), mark = 7, pair = (2, 2.5), buf = [4, 5, 6], inner = Plain { a = 2, b = 2 } },
                ];
                let sp: *mut State = states.asPtr();
                unsafe {
                    show(sp[1]);
                    put(sp, sp.offset(1).read());
                    show(states[0]);
                    println(f"{sp.offset(1).address() - sp.address() == sizeOf<State>() as uint}");
                    let own = alloc<State>(2);
                    own[1] = states[1];
                    own[0].kind = Kind.Named { code = 3, size = 500 };
                    show(own[0]);
                    show(own[1]);
                    free(own);
                }
            }
            """));
        var (exit, _, error) = profile == "release" ? Run("build", "-C", dir, "--release") : Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var ran = Lyric5.Toolchain.ProcessRunner.Run(
            Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal("3 40 7 8\nbusy 9 7 2 6 2 2\nbusy 9 7 2 6 2 2\ntrue\nnamed 3 500 0 0 0 0 0\nbusy 9 7 2 6 2 2\n",
            ran.Stdout.Replace("\r\n", "\n"));
    }

    /// <summary>A pointer that crosses into C and points at what C does not hold was taken
    /// before pointees were asked: it is warned of, wherever it crosses, and builds.</summary>
    [Theory]
    [InlineData("struct P { a: int }\nextern \"C\" fn take(p: *mut P): void;", "a 'P'")]
    [InlineData("import std.ffi { Ptr };\nstruct P { a: int }\nextern \"C\" fn take(p: Ptr<P>): void;", "a 'P'")]
    [InlineData("import std.ffi { Ptr };\nstruct P { a: int }\n@Layout(C)\nstruct H { p: Ptr<P> }", "a 'P'")]
    [InlineData("struct P { a: int }\nextern \"C\" fn take(p: ?*P): void;", "a 'P'")]
    [InlineData("struct P { a: int }\nextern \"C\" fn take(p: *mut *mut P): void;", "a 'P'")]
    [InlineData("struct P { a: int }\nextern \"C\" fn give(): *P;", "a 'P'")]
    [InlineData("struct P { a: int }\nextern \"C\" fn each(f: extern \"C\" fn(*mut P) -> void): void;", "a 'P'")]
    [InlineData("struct P { a: int }\n@Layout(C)\nstruct H { next: ?*mut P }", "a 'P'")]
    [InlineData("struct P { a: int }\nextern \"C\" fn log(n: int, ...): void;\nfn f(p: *P): void { unsafe { log(1, p); } }", "a 'P'")]
    [InlineData("pub struct P { a: int }\n@Export(\"app_take\")\npub fn take(p: *P): void {}", "a 'P'")]
    [InlineData("extern \"C\" fn take(p: *(int, int)): void;", "a '(int, int)'")]
    public void A_pointer_at_what_c_does_not_hold_is_warned_where_it_crosses(string declarations, string at)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", declarations + "\n\nfn main(): void {\n}\n"));
        var (exit, _, error) = Run("build", "-C", dir, "--emit", "ir");
        Assert.True(exit == 0, error);
        Assert.Contains("warning[LYR-SEM0214]: C reads " + at + " behind this pointer", error);
        Assert.Contains("cast<void>()", error);
        // once each, however often the type is resolved
        Assert.Equal(1, error.Split("warning[LYR-SEM0214]").Length - 1);
    }

    /// <summary>From edition 5.4 it is refused; a struct without a
    /// field stays a handle.</summary>
    [Fact]
    public void From_edition_5_4_a_pointer_at_what_c_does_not_hold_is_an_error()
    {
        var dir = Package(("lyric.toml", "[package]\nname = \"app\"\nversion = \"0.1.0\"\nedition = \"5.4\"\n"),
            ("src/main.lyr", "struct P { a: int }\nstruct Window {}\nextern \"C\" fn take(p: *mut P): void;\n"
                + "extern \"C\" fn open(p: *mut Window): void;\n\nfn main(): void {\n}\n"));
        var (exit, _, error) = Run("check", "-C", dir, "--color", "never");
        Assert.True(exit == 1, error);
        Assert.Contains("error[LYR-SEM0214]: C reads a 'P' behind this pointer", error);
        Assert.Equal(1, error.Split("LYR-SEM0214]").Length - 1);
        Assert.DoesNotContain("An edition after 5", error);
    }

    /// <summary>What C reads behind a pointer it may read: an <c>@Layout(C)</c> struct, an
    /// <c>@Layout</c> enum, a pointer to either, and nothing in particular.</summary>
    [Fact]
    public void A_pointer_to_what_c_holds_crosses_into_c()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            @Layout(C)
            struct Node { next: ?*mut Node, value: int }
            @Layout(uint8)
            enum Colour { Red, Green }
            struct Window {}
            extern "C" {
                type Handle;
                fn window(p: *mut Window): ?*Window;
                fn node(p: *mut Node): void;
                fn nodes(p: **Node): void;
                fn colour(p: *mut Colour): void;
                fn handle(p: *mut *mut Handle): void;
                fn bytes(p: *mut void): void;
            }

            fn main(): void {}
            """));
        var (exit, _, error) = Run("build", "-C", dir, "--emit", "ir");
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("LYR-SEM0214", error);
    }

    /// <summary>The header of a library writes a pointer that only reads as <c>const</c>, and a
    /// C compiler holds the export to it.</summary>
    [Fact]
    public void The_header_of_a_library_says_which_pointers_only_read()
    {
        var dir = Package(
            ("lyric.toml", AppManifest),
            ("src/lib.lyr", """
                @Export("app_sum")
                pub fn sum(a: *int, b: *mut int, c: **mut int): int {
                    unsafe { return a.read() + b.read() + c.read().read(); }
                }

                """));
        var (exit, _, error) = Run("build", "-C", dir, "--lib");
        Assert.True(exit == 0, error);
        var header = File.ReadAllText(Path.Combine(ExportTests.OutOf(dir), "app.h"));
        Assert.Contains("int64_t app_sum(int64_t const *a, int64_t *b, int64_t *const *c);", header);
    }
}
