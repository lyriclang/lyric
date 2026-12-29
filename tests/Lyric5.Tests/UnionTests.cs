using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>union</c>: fields that share one storage, with C as the oracle for its size and for the bytes
/// each side reads of what the other wrote.
/// </summary>
[Collection("console")]
public class UnionTests
{
    private const string Manifest = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string C = """
        #include <stdint.h>
        typedef union { int64_t i; double d; uint8_t b[8]; } Number;
        typedef struct { uint8_t kind; Number n; int32_t after; } Tagged;
        int64_t number_size(void) { return sizeof(Number) * 1000 + sizeof(Tagged); }
        int64_t number_int(const Number *n) { return n->i; }
        void number_set(Number *n, double d) { n->d = d; }
        double number_byvalue(Number n) { return n.d * 2; }
        Number number_make(int64_t i) { Number n; n.i = i; return n; }
        int64_t tagged_read(const Tagged *t) { return t->kind * 1000000 + t->n.i * 1000 + t->after; }

        """;

    private static string Program(string lyric) => Package(
        ("lyric.toml", Manifest), ("native/unions.c", C), ("src/main.lyr", lyric));

    [Fact]
    public void A_union_shares_its_storage_the_way_C_lays_it_out()
    {
        var dir = Program("""
            import std.ffi;
            import std.core { sizeOf };
            import std.io { println };

            union Number { i: int64, d: float64, b: uint8[8] }

            @Layout(C)
            struct Tagged { var kind: uint8, var n: Number, var after: int32 }

            extern "C" {
                fn number_size(): int64;
                fn number_int(n: *Number): int64;
                fn number_set(n: *mut Number, d: float64): void;
                fn number_byvalue(n: Number): float64;
                fn number_make(i: int64): Number;
                fn tagged_read(t: *Tagged): int64;
            }

            class Holder { var n: Number = Number { i = 7 } }

            fn main(): void {
                var n = Number { d = 1.5 };
                println(f"{sizeOf<Number>() * 1000 + sizeOf<Tagged>()} {number_size()} {number_byvalue(n)}");
                unsafe { println(f"{n.d} {n.b[7]}"); }
                n.i = 41;
                unsafe { println(f"{n.i} {number_int(&n)}"); }
                n.b[0] = 42u8;
                number_set(&n, 2.5);
                unsafe { println(f"{n.d}"); }
                let made = number_make(9);
                let copy = made;
                unsafe { n.i += 1; println(f"{copy.i} {made.i}"); }
                let t = Tagged { kind = 2u8, n = Number { i = 3 }, after = 4i32 };
                let many: Number[] = [Number { i = 1 }, Number { d = 0.5 }];
                let h = Holder {};
                unsafe { println(f"{tagged_read(&t)} {many[0].i} {many[1].d} {h.n.i}"); }
            }
            """);
        try
        {
            Assert.Equal("8024 8024 3.0\n1.5 63\n41 41\n2.5\n9 9\n2003004 1 0.5 7\n", BuildAndRun(dir, "app", "build", "-C", dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("fn f(): void { let u = U { i = 1 }; let a = u.i; }", "LYR-SEM0233]: '.i' of 'union U' reads bytes")]
    [InlineData("fn f(): void { var u = U { i = 1 }; u.i += 1; }", "LYR-SEM0233]: '.i' of 'union U' reads bytes")]
    [InlineData("fn f(): void { let u = U { i = 1 }; u.i = 2; }", "LYR-SEM0019]")]
    [InlineData("fn f(): void { let w = U { i = 1, d = 2.0 }; }", "LYR-SEM0106]: initializer for 'union U' writes 2 fields")]
    [InlineData("fn f(): void { let w = U { }; }", "LYR-SEM0106]: initializer for 'union U' writes 0 fields")]
    [InlineData("fn f(): void { let u = U { i = 1 }; let v = u with { i = 2 }; }", "LYR-SEM0116]")]
    [InlineData("fn f(): void { let u = U { i = 1 }; let e = u == u; }", "LYR-SEM0059]")]
    [InlineData("fn f(u: U): void { match (u) { U { i = 1 } => {}, _ => {} } }", "LYR-SEM0031]: 'U' is no struct")]
    [InlineData("union G<T> { x: int }", "LYR-SEM0099]: 'union G' is generic")]
    [InlineData("union S { s: string }", "LYR-SEM0099]: 'union S' holds no 'string'")]
    [InlineData("union E { }", "LYR-SEM0099]: 'union E' has no field")]
    [InlineData("union D { a: int = 1 }", "LYR-SEM0099]: 'union D' gives no field a default")]
    [InlineData("interface I { fn f(): void; }\nunion J :: I { a: int, fn f(): void {} }", "LYR-SEM0099]: 'union J' lists an interface")]
    [InlineData("fn make(): int { let u = U { i = 1 }; unsafe { return u.i; } }\nfn f(): void { let _ = comptime make(); }", "LYR-CT0005]")]
    public void What_a_union_may_not_do_is_refused(string lyric, string message)
    {
        var dir = Program($$"""
            union U { i: int64, d: float64 }

            {{lyric}}

            fn main(): void {
            }
            """);
        try
        {
            var (exit, _, stderr) = Run("check", "-C", dir);
            Assert.NotEqual(0, exit);
            Assert.Contains(message, stderr);
        }
        finally { Directory.Delete(dir, true); }
    }
}
