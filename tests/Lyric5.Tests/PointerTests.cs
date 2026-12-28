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
    public void What_a_pointer_may_not_do_is_refused(string declarations, string why)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", declarations + "\n\nfn main(): void {\n}\n"));
        var (exit, _, error) = Run("build", "-C", dir, "--emit", "ir");
        Assert.Equal(1, exit);
        Assert.Contains("error[" + why, error);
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
