using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// The shapes inside one another, with C as the oracle: unions, packed and aligned structs and
/// <c>bits</c> nested, C's own bit fields against the named ranges, and every size and offset asked
/// of both sides.
/// </summary>
[Collection("console")]
public class LayoutOracleTests
{
    private const string Manifest = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string C = """
        #include <stdint.h>
        #include <stddef.h>
        #include <string.h>
        typedef struct __attribute__((packed)) { uint8_t tag; uint64_t big; uint16_t tail; } Tight;
        typedef struct __attribute__((aligned(16))) { uint8_t a; } Wide;
        /* C's own bit fields, least significant first */
        typedef struct {
            uint32_t ready : 1; uint32_t mode : 3; uint32_t speed : 2; uint32_t : 2;
            int32_t offset : 4; uint32_t : 4; uint32_t count : 16;
        } Fields;
        typedef struct { uint8_t lead; Tight tight; uint8_t mid; Wide wide; Fields fields; } Outer;
        typedef union { Tight tight; uint32_t word; uint8_t raw[11]; Fields fields; } Either;
        typedef struct { uint8_t lead; Either items[2]; uint16_t end; } Held;

        int64_t shapes_size(int64_t which) {
            switch (which) {
                case 0: return sizeof(Tight);
                case 1: return sizeof(Wide);
                case 2: return sizeof(Outer);
                case 3: return sizeof(Either);
                case 4: return sizeof(Held);
                case 5: return offsetof(Outer, tight) * 1000000 + offsetof(Outer, wide) * 1000 + offsetof(Outer, fields);
                default: return offsetof(Held, items) * 1000 + offsetof(Held, end);
            }
        }
        void outer_write(Outer *o) {
            memset(o, 0, sizeof *o);
            o->lead = 1; o->tight.tag = 2; o->tight.big = 0x1122334455667788ull; o->tight.tail = 3;
            o->mid = 4; o->wide.a = 5;
            o->fields.ready = 1; o->fields.mode = 5; o->fields.speed = 2; o->fields.offset = -3; o->fields.count = 700;
        }
        int64_t outer_read(const Outer *o) {
            return o->lead + o->tight.tag * 10 + (o->tight.big == 0x1122334455667788ull) * 100 + o->tight.tail * 1000
                + o->mid * 10000 + o->wide.a * 100000 + o->fields.ready * 1000000 + o->fields.mode * 10000000LL
                + o->fields.speed * 100000000LL + (o->fields.offset + 8) * 1000000000LL + o->fields.count * 100000000000LL;
        }
        void held_write(Held *h) {
            memset(h, 0, sizeof *h);
            h->lead = 9; h->items[0].word = 0x01020304u; h->items[1].tight.tag = 7; h->items[1].tight.tail = 8; h->end = 11;
        }
        int64_t held_read(const Held *h) {
            return h->lead + h->items[0].raw[0] * 100 + h->items[1].tight.tag * 10000 + h->items[1].tight.tail * 1000000
                + h->end * 100000000LL;
        }
        Outer outer_make(void) { Outer o; outer_write(&o); return o; }
        int64_t outer_byvalue(Outer o) { return outer_read(&o); }

        """;

    [Theory]
    [InlineData("debug")]
    [InlineData("release")]
    public void Nested_shapes_lie_where_C_lays_them(string profile)
    {
        var dir = Package(("lyric.toml", Manifest), ("native/layouts.c", C), ("src/main.lyr", """
            import std.ffi;
            import std.core { sizeOf };
            import std.io { println };

            @Packed @Layout(C)
            struct Tight { var tag: uint8, var big: uint64, var tail: uint16 }

            @Align(16) @Layout(C)
            struct Wide { var a: uint8 }

            bits Fields: uint32 {
                ready: bool at 0,
                mode: uint8 at 1..=3,
                speed: uint8 at 4..=5,
                offset: int8 at 8..=11,
                count: uint16 at 16..=31,
            }

            @Layout(C)
            struct Outer { var lead: uint8, var tight: Tight, var mid: uint8, var wide: Wide, var fields: Fields }

            union Either { tight: Tight, word: uint32, raw: uint8[11], fields: Fields }

            @Layout(C)
            struct Held { var lead: uint8, var items: Either[2], var end: uint16 }

            extern "C" {
                fn shapes_size(which: int64): int64;
                fn outer_write(o: *mut Outer): void;
                fn outer_read(o: *Outer): int64;
                fn held_write(h: *mut Held): void;
                fn held_read(h: *Held): int64;
                fn outer_make(): Outer;
                fn outer_byvalue(o: Outer): int64;
            }

            fn main(): void {
                println(f"{sizeOf<Tight>()} {sizeOf<Wide>()} {sizeOf<Outer>()} {sizeOf<Either>()} {sizeOf<Held>()}");
                println(f"{shapes_size(0)} {shapes_size(1)} {shapes_size(2)} {shapes_size(3)} {shapes_size(4)}");
                println(f"{shapes_size(5)} {shapes_size(6)}");

                // C writes, Lyric reads
                var o = outer_make();
                let f = o.fields;
                println(f"{o.lead} {o.tight.tag} {o.tight.big} {o.tight.tail} {o.mid} {o.wide.a}");
                println(f"{f.ready} {f.mode} {f.speed} {f.offset} {f.count}");

                // Lyric writes, C reads
                o.lead = 2u8;
                o.tight.big = 5u64;
                o.tight.tail = 6u16;
                o.wide.a = 7u8;
                o.fields.mode = 2u8;
                o.fields.offset = 5i8;
                o.fields.count = 65535u16;
                println(f"{outer_read(&o)} {outer_byvalue(o)}");
                unsafe {
                    let p: *mut Outer = &o;
                    p.tight.tag = 9u8;
                    p.fields.ready = false;
                }
                println(f"{outer_read(&o)}");

                var h = Held { lead = 0u8, items = [Either { word = 0u32 }, Either { word = 0u32 }], end = 0u16 };
                held_write(&h);
                unsafe {
                    println(f"{h.lead} {h.items[0].word} {h.items[0].raw[3]} {h.items[1].tight.tag} {h.items[1].tight.tail} {h.end}");
                }
                h.items[0].word = 5u32;
                h.items[1].tight.tail = 2u16;
                h.end = 3u16;
                println(f"{held_read(&h)}");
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
            Assert.Equal("11 16 48 12 32\n11 16 48 12 32\n1016032 4028\n1 2 1234605616436508552 3 4 5\ntrue 5 2 -3 700\n6553513221746022 6553513221746022\n6553513220746092\n9 16909060 1 7 8 11\n302070509\n", ran.Stdout.Replace("\r\n", "\n"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
