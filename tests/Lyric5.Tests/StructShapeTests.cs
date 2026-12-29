using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>@Packed</c> and <c>@Align(n)</c> on a struct, with C as the oracle for where every field lies:
/// it reads what Lyric wrote and Lyric reads what it wrote, by value and behind a pointer.
/// </summary>
[Collection("console")]
public class StructShapeTests
{
    private const string Manifest = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string C = """
        #include <stdint.h>
        #include <stddef.h>
        typedef struct __attribute__((packed)) { uint8_t kind; int32_t length; uint16_t flags; uint8_t name[3]; } Head;
        typedef struct __attribute__((aligned(16))) { int32_t a; } Wide;
        int64_t head_size(void) { return sizeof(Head); }
        int64_t head_read(const Head *h) { return h->kind + h->length * 10 + h->flags * 1000000 + h->name[2] * 100000000LL; }
        void head_write(Head *h) { h->kind = 7; h->length = -5; h->flags = 9; h->name[0] = 1; h->name[2] = 2; }
        int64_t head_byvalue(Head h) { return h.length; }
        Head head_make(void) { Head h = {1, 2, 3, {4, 5, 6}}; return h; }
        int64_t wide_off(const Wide *w) { return (int64_t)((uintptr_t)w % 16) ; }
        int64_t wide_sum(const Wide *w, int64_t n) { int64_t s = 0; for (int64_t i = 0; i < n; i++) s = s * 100 + w[i].a; return s; }

        """;

    private static string Program(string lyric) => Package(
        ("lyric.toml", Manifest), ("native/shapes.c", C), ("src/main.lyr", lyric));

    [Fact]
    public void Packed_and_aligned_structs_lie_where_C_lays_them()
    {
        var dir = Program("""
            import std.ffi;
            import std.core { sizeOf };
            import std.io { println };

            @Packed @Layout(C)
            struct Head { var kind: uint8, var length: int32, var flags: uint16, var name: uint8[3] }

            @Align(16) @Layout(C)
            struct Wide { var a: int32 }

            extern "C" {
                fn head_size(): int64;
                fn head_read(h: *Head): int64;
                fn head_write(h: *mut Head): void;
                fn head_byvalue(h: Head): int64;
                fn head_make(): Head;
                fn wide_off(w: *Wide): int64;
                fn wide_sum(w: *Wide, n: int64): int64;
            }

            interface Shows { fn show(): int32; }
            struct Boxed :: Shows { fn show(): int32 { return this.w.a + this.t.a; } tag: uint8, w: Wide, t: Wide }
            class Holder { var tag: uint8 = 1u8, var w: Wide = Wide { a = 5i32 } }

            fn take(s: Shows): int32 { return s.show(); }

            fn main(): void {
                var h = Head { kind = 1u8, length = 2i32, flags = 3u16, name = [4u8, 5u8, 6u8] };
                println(f"{sizeOf<Head>()} {head_size()} {head_read(&h)} {head_byvalue(h)}");
                head_write(&h);
                println(f"{h.kind} {h.length} {h.flags} {h.name[0]} {h.name[1]} {h.name[2]}");
                h.length += 100i32;
                let made = head_make();
                println(f"{h.length} {made.kind} {made.length} {made.flags} {made.name[2]} {made.name[0]}");
                let ws: Wide[] = [Wide { a = 1i32 }, Wide { a = 2i32 }, Wide { a = 3i32 }];
                let c = Holder {};
                println(f"{sizeOf<Wide>()} {wide_sum(ws.asPtr(), 3)} {wide_off(ws.asPtr())} {c.w.a} {take(Boxed { tag = 1u8, w = Wide { a = 20i32 }, t = Wide { a = 22i32 } })}");
            }
            """);
        try
        {
            Assert.Equal("10 10 603000021 2\n7 -5 9 1 5 2\n95 1 2 3 6 4\n16 10203 0 5 42\n", BuildAndRun(dir, "app", "build", "-C", dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("@Packed struct S { text: string }", "LYR-SEM0099]: a '@Packed' struct holds no 'string'")]
    [InlineData("struct P { x: int32 }\n@Packed struct S { p: P }", "LYR-SEM0099]: a '@Packed' struct holds no 'P'")]
    [InlineData("@Packed struct S { v: int32[2] }", "LYR-SEM0099]: a '@Packed' struct holds no 'int32[2]'")]
    [InlineData("@Packed class S { x: int = 0 }", "LYR-SEM0099]: '@Packed' lays out one struct")]
    [InlineData("@Align(3) struct S { x: int }", "LYR-SEM0099]: '@Align' takes a power of two up to 16")]
    [InlineData("@Align(64) struct S { x: int }", "LYR-SEM0099]: '@Align' takes a power of two up to 16")]
    [InlineData("@Packed struct S { var a: uint8, var b: int32 }\nfn bump(&n: int32): void { n += 1i32; }\nfn f(): void { var s = S { a = 1u8, b = 2i32 }; bump(&s.b); }",
        "LYR-SEM0156]: '&' hands the call a place it may write, and this is none — 'b' is a field of the '@Packed' struct 'S'")]
    [InlineData("@Packed struct S { var a: uint8, var b: int32 }\nfn f(): void { var s = S { a = 1u8, b = 2i32 }; unsafe { let p: *int32 = &s.b; } }",
        "LYR-SEM0156]: '&' gives no address of this — 'b' is a field of the '@Packed' struct 'S'")]
    public void What_a_packed_or_aligned_struct_may_not_be_is_refused(string lyric, string message)
    {
        var dir = Program($$"""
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

    [Fact]
    public void A_library_header_lays_its_structs_out_the_same_way()
    {
        var dir = Package(
            ("lyric.toml", "[package]\nname = \"hd\"\nversion = \"1.0.0\"\n\n[lib]\n"),
            ("src/lib.lyr", """
                module;

                @Packed @Layout(C)
                pub struct Head { var kind: uint8, var length: int32 }

                @Align(16) @Layout(C)
                pub struct Wide { var a: int32 }

                @Export("hd_head")
                pub fn head(w: Wide): Head {
                    return Head { kind = 1u8, length = w.a };
                }
                """));
        try
        {
            var (exit, _, stderr) = Run("build", "-C", dir, "--lib");
            Assert.True(exit == 0, stderr);
            var header = File.ReadAllText(Path.Combine(dir, "out", "debug", Lyric5.Toolchain.Target.Host.Triple, "hd.h"))
                .Replace("\r\n", "\n");
            Assert.Contains("#pragma pack(push, 1)\ntypedef struct hd_Head {", header);
            Assert.Contains("typedef struct __declspec(align(16)) hd_Wide {", header);
            Assert.Contains("typedef struct __attribute__((aligned(16))) hd_Wide {", header);
        }
        finally { Directory.Delete(dir, true); }
    }
}
