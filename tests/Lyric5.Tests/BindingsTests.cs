using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// Bindings (spec 15 §5.4): a module of the package made from a C header for the build's target
/// — functions with their variadic arguments, structs, enums, typedefs, pointers to functions,
/// constants —, what it cannot write listed at its end, made anew only where what it was made
/// of changed; and <c>lyric bindgen</c> (spec 14 §2 rule 6). Through <c>Main</c>, so in the
/// console collection.
/// </summary>
[Collection("console")]
public class BindingsTests
{
    /// <summary>A header with one of each thing the generator writes, and one of each it leaves out.</summary>
    internal const string GeoH = """
        #ifndef GEO_H
        #define GEO_H
        #include <stdint.h>
        #include <stddef.h>
        #include <stdbool.h>
        #define GEO_MAX 10
        #define GEO_HEX 0x1F
        #define GEO_NAME "geo"
        #define GEO_PI 3.14f
        #define GEO_SQ(x) ((x) * (x))
        typedef struct { float x, y; } Vec2;
        typedef struct Box { Vec2 min, max; float m[2][2]; const char *label; struct Box *next; } Box;
        typedef struct Handle Handle;
        typedef enum { SHAPE_DOT = 1, SHAPE_LINE, SHAPE_BOX = 1 << 3 } Shape;
        typedef int (*Visit)(int value, const char *name);
        union Any { int i; float f; };
        struct Packed { int a : 3; };
        int GeoAdd(int a, int b);
        float geo_length(Vec2 v);
        int geo_visit(Visit f, int n);
        long long geo_sum(int n, ...);
        const char *geo_name(void);
        size_t geo_len(const char *s);
        Handle *geo_open(void);
        bool geo_flag(bool on);
        float geo_area(Box b);
        static inline int geo_twice(int x) { return 2 * x; }
        extern int geo_count;
        void geo_any(union Any a);
        typedef int string;
        int geo_box_nulls(Box b);
        Box geo_box_make(void);
        #endif
        """;

    internal const string GeoC = """
        #include "geo.h"
        #include <math.h>
        #include <stdarg.h>
        #include <string.h>
        int geo_count = 0;
        int GeoAdd(int a, int b) { return a + b; }
        float geo_length(Vec2 v) { return sqrtf(v.x * v.x + v.y * v.y); }
        int geo_visit(Visit f, int n) { return f ? f(n, "visited") : -1; }
        long long geo_sum(int n, ...) { va_list ap; va_start(ap, n); long long s = 0; for (int i = 0; i < n; i++) s += va_arg(ap, long long); va_end(ap); return s; }
        const char *geo_name(void) { return "geo"; }
        size_t geo_len(const char *s) { return strlen(s); }
        Handle *geo_open(void) { return NULL; }
        bool geo_flag(bool on) { return !on; }
        float geo_area(Box b) { return (b.max.x - b.min.x) * (b.max.y - b.min.y) + b.m[1][1]; }
        void geo_any(union Any a) { (void)a; }
        int geo_box_nulls(Box b) { return (b.label == NULL) + 2 * (b.next == NULL); }
        Box geo_box_make(void) { Box b = {0}; b.label = "made"; return b; }
        """;

    private const string GeoMain = """
        import std.io { println };
        import std.ffi { CStr };
        import app.geo { GeoAdd, geo_length, geo_visit, geo_sum, geo_name, geo_len, geo_open, geo_flag, Vec2, Shape, SHAPE_LINE, SHAPE_BOX, GEO_MAX, GEO_HEX, GEO_NAME };

        fn twice(value: int32, _name: ?CStr): int32 {
            return value * 2;
        }

        fn main(): void {
            let s: Shape = SHAPE_BOX;
            let name = geo_name();
            println(f"{GeoAdd(2, 3)} {geo_length(Vec2 { x = 3.0, y = 4.0 })} {geo_visit(twice, 21)} {geo_sum(3, 1, 2, 3)} {geo_len("abcd")}");
            println(f"{SHAPE_LINE} {s} {GEO_MAX} {GEO_HEX} {GEO_NAME} {name!.length()} {geo_open() == null} {geo_flag(false)}");
        }
        """;

    private static string Geo(string main = GeoMain, string native = "") =>
        Package(("lyric.toml", AppManifest + "\n[native]\nsources = [\"native/*.c\"]\ninclude = [\"native\"]\n"
                               + "bindings = [{ header = \"native/geo.h\", module = \"geo\" }]\n" + native),
            ("native/geo.h", GeoH), ("native/geo.c", GeoC), ("src/main.lyr", main));

    private static string Module(string dir, Target? target = null) =>
        File.ReadAllText(Path.Combine(dir, "out", "cache", "bindings", (target ?? Target.Host).Triple, "app", "geo.lyr"));

    [Fact]
    public void A_header_becomes_a_module_the_program_calls()
    {
        var dir = Geo();
        Assert.Equal("5 5.0 42 6 4\n2 8 10 31 geo 3 true true\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>A bound struct's fields are written in place, and a pointer field may be null —
    /// one word, C's null: C reads what Lyric wrote, and Lyric what C made. The fields were
    /// neither writable nor optional, so a null pointer C left in a struct had no Lyric value.</summary>
    [Fact]
    public void A_bound_structs_fields_are_written_and_its_pointers_may_be_null()
    {
        var dir = Geo("""
            import std.io { println };
            import app.geo { Box, Vec2, geo_area, geo_box_nulls, geo_box_make, geo_name };

            fn main(): void {
                var b = Box {
                    min = Vec2 { x = 0.0, y = 0.0 },
                    max = Vec2 { x = 2.0, y = 3.0 },
                    m = [0.0, 0.0, 0.0, 0.5],
                    label = null,
                    next = null,
                };
                println(f"{geo_box_nulls(b)}");
                b.label = geo_name();
                b.max.x = 4.0;
                println(f"{geo_box_nulls(b)} {geo_area(b)}");
                let made = geo_box_make();
                println(f"{made.label!.length()} {made.next == null}");
            }

            """);
        Assert.Equal("3\n2 12.5\n4 true\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary>What the module holds, as the spec says to write it — and what it leaves out, listed.</summary>
    [Fact]
    public void The_module_writes_what_crosses_and_lists_the_rest()
    {
        var dir = Geo();
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var module = Module(dir);
        foreach (var line in new[]
                 {
                     "import std.ffi { CStr, Ptr };",
                     "@Layout(C)\npub struct Vec2 {\n    pub var x: float32,\n    pub var y: float32,\n}",
                     // every field written as C writes it; a pointer field may be null, as C's;
                     // an array of arrays is one array
                     "@Layout(C)\npub struct Box {\n    pub var min: Vec2,\n    pub var max: Vec2,\n    pub var m: float32[4],\n    pub var label: ?CStr,\n    pub var next: ?Ptr<Box>,\n}",
                     "pub type Shape = int32;",
                     "pub let SHAPE_DOT: Shape = 1;\npub let SHAPE_LINE: Shape = 2;\npub let SHAPE_BOX: Shape = 8;",
                     "pub type Visit = extern \"C\" fn(int32, ?CStr) -> int32;",
                     "pub extern \"C\" fn GeoAdd(a: int32, b: int32): int32;",
                     "pub extern \"C\" fn geo_visit(f: ?Visit, n: int32): int32;",
                     "pub extern \"C\" fn geo_sum(n: int32, ...): int64;",
                     "pub extern \"C\" fn geo_name(): ?CStr;",
                     "pub extern \"C\" fn geo_len(s: ?CStr): uint;",
                     // a struct C declares without its fields is an address
                     "pub extern \"C\" fn geo_open(): ?Ptr<void>;",
                     // an integer as C types its literal: the first of int32 and int64 it fits
                     "pub let GEO_MAX: int32 = 10;",
                     "pub let GEO_HEX: int32 = 31;",
                     "pub let GEO_NAME: string = \"geo\";",
                     // a builtin type's name is no declaration's
                     "pub type string_ = int32;",
                     "// Left out:",
                     "// - GEO_PI (geo.h:9): its body is no integer and no string literal",
                     "// - GEO_SQ (geo.h:10): a function-like macro is no declaration",
                     "// - union Any (geo.h:16): a union does not cross",
                     "// - struct Packed (geo.h:17): its field 'a' is a bit field, which does not cross",
                     "// - geo_twice (geo.h:27): a static or inline function has no symbol to link",
                     "// - geo_count (geo.h:28): a variable does not cross",
                     "// - geo_any (geo.h:29): its parameter 'a' is a union ('Any')",
                 })
            Assert.Contains(line, module);
        // nothing of the system's headers
        Assert.DoesNotContain("int8_t", module);
        Assert.DoesNotContain("pub type size_t", module);
    }

    /// <summary>A struct C lays out another way than <c>@Layout(C)</c> would lay out its fields —
    /// packed, or with a raised alignment — is left out and listed; it was written as an ordinary
    /// one, and its fields read and written at the wrong places. The sizes of the kept ones are
    /// C's, and C reads each field where Lyric wrote it.</summary>
    [Fact]
    public void A_struct_C_lays_out_another_way_is_left_out()
    {
        const string header = """
            #ifndef LAY_H
            #define LAY_H
            #include <stdint.h>
            #include <stddef.h>
            #pragma pack(push, 1)
            struct packed_hdr { uint8_t kind; uint32_t size; };
            #pragma pack(pop)
            struct __attribute__((packed)) packed_attr { uint8_t kind; uint32_t size; };
            struct __attribute__((aligned(64))) lined { uint32_t n; };
            struct member_up { uint8_t a; __attribute__((aligned(16))) uint32_t b; };
            typedef struct { uint8_t a; uint64_t b; } __attribute__((packed)) Anon;
            struct holds { struct packed_hdr head; int n; };
            typedef struct { uint8_t x; double y; } Inner;
            typedef enum { RED, GREEN } Color;
            typedef struct Kept { uint8_t a; uint32_t b; uint16_t c[3]; Inner in; Color d; size_t e; } Kept;
            struct packed_hdr *make_hdr(void);
            uint32_t read_hdr(const struct packed_hdr *h);
            void take_hdr(struct packed_hdr h);
            int kept_size(void);
            int inner_size(void);
            int kept_as_written(Kept k);
            #endif
            """;
        const string source = """
            #include "lay.h"
            static struct packed_hdr held = { 1, 4096 };
            struct packed_hdr *make_hdr(void) { return &held; }
            uint32_t read_hdr(const struct packed_hdr *h) { return h->size; }
            void take_hdr(struct packed_hdr h) { (void)h; }
            int kept_size(void) { return (int)sizeof(Kept); }
            int inner_size(void) { return (int)sizeof(Inner); }
            int kept_as_written(Kept k) {
                return k.a == 1 && k.b == 2 && k.c[0] == 3 && k.c[2] == 5 && k.in.x == 6 && k.in.y == 7.5 && k.d == GREEN && k.e == 9;
            }
            """;
        var dir = Package(("lyric.toml", AppManifest + "\n[native]\nsources = [\"native/*.c\"]\ninclude = [\"native\"]\n"
                               + "bindings = [{ header = \"native/lay.h\", module = \"geo\" }]\n"),
            ("native/lay.h", header), ("native/lay.c", source), ("src/main.lyr", """
                import std.io { println };
                import std.meta { sizeOf };
                import app.geo { Kept, Inner, GREEN, make_hdr, read_hdr, kept_size, inner_size, kept_as_written };

                fn main(): void {
                    let k = Kept { a = 1, b = 2, c = [3, 4, 5], in_ = Inner { x = 6, y = 7.5 }, d = GREEN, e = 9 };
                    println(f"{sizeOf<Kept>() == kept_size() as int} {sizeOf<Inner>() == inner_size() as int}");
                    println(f"{kept_as_written(k)} {read_hdr(make_hdr())}");
                }

                """));
        Assert.Equal("true true\n1 4096\n", BuildAndRun(dir, "app", "build", "-C", dir));
        var module = Module(dir);
        const string why = "C does not lay it out as '@Layout(C)' lays out its fields — it is packed, or its alignment raised";
        foreach (var name in new[] { "packed_hdr", "packed_attr", "lined", "member_up", "Anon" })
        {
            Assert.DoesNotContain($"pub struct {name} ", module);
            Assert.Matches($@"// - struct {name} \(lay\.h:\d+\): {System.Text.RegularExpressions.Regex.Escape(why)}", module);
        }
        Assert.Contains("its field 'head' is the struct 'packed_hdr', which is left out", module);
        Assert.Contains("its parameter 'h' is the struct 'packed_hdr', which is left out", module);
        Assert.Contains("pub extern \"C\" fn make_hdr(): ?Ptr<void>;", module);
    }

    /// <summary>No lint looks at the module: C's names are not Lyric's, and most of it goes unused.</summary>
    [Fact]
    public void No_lint_looks_at_the_module()
    {
        // the module is compiled where it is imported: C's SHAPE_DOT would be named wrong, and Box
        // hides the prelude's
        var dir = Geo("import std.io { println };\nimport app.geo { GeoAdd };\n\nfn main(): void {\n    println(f\"{GeoAdd(1, 2)}\");\n}\n");
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("geo.lyr", error);
        Assert.DoesNotContain("warning", error);
    }

    /// <summary>C's types differ between targets: the module is the target's — a <c>long</c> is 32
    /// bits on Windows, a <c>char</c> unsigned on Linux for Arm —, and the program links for each.</summary>
    [CrossTargetFact]
    public void The_module_is_made_for_each_target()
    {
        var dir = Geo(native: "\n[native.windows]\ndefines = [\"GEO_WINDOWS\"]\n");
        File.AppendAllText(Path.Combine(dir, "native", "geo.h"), "\nlong geo_long(long x);\nchar geo_char(char c);\n");
        File.AppendAllText(Path.Combine(dir, "native", "geo.c"), "\nlong geo_long(long x) { return x; }\nchar geo_char(char c) { return c; }\n");
        foreach (var target in Target.Tier1)
        {
            var (exit, _, error) = Run("build", "-C", dir, "--target", target.Triple);
            Assert.True(exit == 0, $"{target}: {error}");
            var module = Module(dir, target);
            Assert.Contains($"for {target.Triple}", module);
            Assert.Contains(target.Os == TargetOs.Windows ? "fn geo_long(x: int32): int32;" : "fn geo_long(x: int64): int64;", module);
            Assert.Contains(target.Arch == "aarch64" && target.Os == TargetOs.Linux ? "fn geo_char(c: uint8): uint8;" : "fn geo_char(c: int8): int8;", module);
        }
    }

    /// <summary>The module is made anew only where what it was made of changed: a second build leaves
    /// it, a header it reads changed makes it anew.</summary>
    [Fact]
    public void The_module_is_made_anew_where_a_header_changed()
    {
        var dir = Geo();
        Assert.Equal(0, Run("build", "-C", dir).Exit);
        var file = Path.Combine(dir, "out", "cache", "bindings", Target.Host.Triple, "app", "geo.lyr");
        var made = File.GetLastWriteTimeUtc(file);
        File.SetLastWriteTimeUtc(file, made.AddMinutes(-5));
        Assert.Equal(0, Run("build", "-C", dir).Exit);
        Assert.Equal(made.AddMinutes(-5), File.GetLastWriteTimeUtc(file));
        // a header the bound one includes, beside it
        File.WriteAllText(Path.Combine(dir, "native", "more.h"), "int geo_more(void);\n");
        File.WriteAllText(Path.Combine(dir, "native", "geo.h"), GeoH.Replace("#include <stdbool.h>", "#include <stdbool.h>\n#include \"more.h\""));
        Assert.Equal(0, Run("build", "-C", dir).Exit);
        Assert.Contains("pub extern \"C\" fn geo_more(): int32;", Module(dir));
        File.WriteAllText(Path.Combine(dir, "native", "more.h"), "int geo_most(void);\n");
        Assert.Equal(0, Run("build", "-C", dir).Exit);
        Assert.Contains("pub extern \"C\" fn geo_most(): int32;", Module(dir));
    }

    [Fact]
    public void A_header_that_does_not_compile_stops_the_build()
    {
        var dir = Geo();
        File.WriteAllText(Path.Combine(dir, "native", "geo.h"), "int geo_add(int a, int b)\n");
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-BLD0005]: app's bindings of 'native/geo.h' for", error);
        Assert.Contains("geo.h:1:26: error: expected function body after function declarator", error);
    }

    [Fact]
    public void A_module_that_lies_under_src_too_is_refused()
    {
        var dir = Geo();
        File.WriteAllText(Path.Combine(dir, "src", "geo.lyr"), "pub fn x(): int {\n    return 1;\n}\n");
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-RES0016]: the module app.geo is made from 'native/geo.h' and lies in src/ too: 'src/geo.lyr'", error);
    }

    /// <summary>A package that declares the package as a dependency imports its bindings as any of
    /// its modules — and the bound package's own C, its header's functions, comes with it.</summary>
    [Fact]
    public void A_dependent_imports_a_packages_bindings()
    {
        var dir = Package(
            ("lyric.toml", AppManifest + "\n[dependencies]\ngeom = { path = \"geom\" }\n"),
            ("src/main.lyr", "import std.io { println };\nimport geom.c { GeoAdd, GEO_MAX };\n\nfn main(): void {\n    println(f\"{GeoAdd(GEO_MAX, 1)}\");\n}\n"),
            ("geom/lyric.toml", "[package]\nname = \"geom\"\nversion = \"0.1.0\"\n\n[native]\nsources = [\"native/*.c\"]\n"
                                + "bindings = [{ header = \"native/geo.h\", module = \"c\" }]\n"),
            ("geom/src/lib.lyr", "pub fn nothing(): void {\n}\n"),
            ("geom/native/geo.h", GeoH), ("geom/native/geo.c", GeoC));
        Assert.Equal("11\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    /// <summary><c>lyric bindgen</c> writes what the build makes, with the package's include and defines.</summary>
    [Fact]
    public void Bindgen_writes_the_module_the_build_makes()
    {
        var dir = Geo();
        Assert.Equal(0, Run("build", "-C", dir).Exit);
        var (exit, output, error) = Run("bindgen", "native/geo.h", "-C", dir);
        Assert.True(exit == 0, error);
        Assert.Equal(Module(dir), output);
        var (other, windows, _) = Run("bindgen", "native/geo.h", "-C", dir, "--target", "x86_64-windows-gnu");
        Assert.Equal(0, other);
        Assert.Contains("// The bindings of native/geo.h for x86_64-windows-gnu", windows);
    }

    [Theory]
    [InlineData("bindings = \"native/geo.h\"\n", "'bindings' of [native] is an array of tables")]
    [InlineData("bindings = [{ header = \"native/geo.h\" }]\n", "an entry of 'bindings' in [native] is not one of tables")]
    [InlineData("bindings = [{ header = \"../geo.h\", module = \"geo\" }]\n", "'../geo.h' in 'bindings' of [native] is no path of the package or a tree's")]
    [InlineData("bindings = [{ header = \"native/geo.h\", module = \"Geo\" }]\n", "'Geo' in 'bindings' of [native] is no module path")]
    [InlineData("bindings = [{ header = \"@ray/raylib.h\", module = \"rl\" }]\n", "'@ray/raylib.h' in 'bindings' of [native] names the source tree 'ray', which [native.vendor] does not hold")]
    public void A_binding_is_written_so(string native, string message)
    {
        var dir = Package(("lyric.toml", AppManifest + "\n[native]\n" + native), ("src/main.lyr", "fn main(): void {\n}\n"));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("error[LYR-PKG0002]: " + message, error);
    }
}
