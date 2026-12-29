using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>type Name;</c> in an <c>extern "C"</c> block: a C struct of which only the name is known. It
/// stands behind a pointer, and C is the one that knows what is in it.
/// </summary>
[Collection("console")]
public class OpaqueTypeTests
{
    private const string Manifest = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string C = """
        #include <stdint.h>
        #include <stdlib.h>
        typedef struct Counter { int64_t n; } Counter;
        Counter *counter_new(void) { return calloc(1, sizeof(Counter)); }
        void counter_bump(Counter *c) { c->n++; }
        int64_t counter_read(const Counter *c) { return c->n; }
        void counter_free(Counter *c) { free(c); }
        void counter_open(Counter **out) { *out = counter_new(); }

        """;

    private static string Program(string lyric) => Package(
        ("lyric.toml", Manifest), ("native/counter.c", C), ("src/main.lyr", lyric));

    [Fact]
    public void A_type_without_content_crosses_behind_a_pointer()
    {
        var dir = Program("""
            import std.io { println };

            extern "C" {
                // known by name only
                type Counter;
                fn counter_new(): ?*mut Counter;
                fn counter_bump(c: *mut Counter): void;
                fn counter_read(c: *Counter): int64;
                fn counter_free(c: *mut Counter): void;
                fn counter_open(out: *mut ?*mut Counter): void;
            }

            struct Holder { var held: ?*mut Counter }

            fn keep<T>(p: *mut T): *mut T { return p; }

            fn main(): void {
                if (let c = counter_new()) {
                    let holder = Holder { held = c };
                    counter_bump(c);
                    unsafe {
                        // there and back: 'cast' names the type, as only a pointer is made
                        let any: *mut void = c;
                        counter_bump(any.cast<Counter>());
                    }
                    // a generic function may hand the pointer on
                    println(f"{counter_read(keep(c))} {holder.held == c}");
                    counter_free(c);
                }
                var out: ?*mut Counter = null;
                counter_open(&out);
                if (let c = out) {
                    counter_bump(c);
                    println(f"{counter_read(c)}");
                    counter_free(c);
                }
            }
            """);
        try
        {
            Assert.Equal("2 true\n1\n", BuildAndRun(dir, "app", "build", "-C", dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("struct S { x: A }", "LYR-SEM0099]: 'A' is a C type without content")]
    [InlineData("fn take(x: A): void {}", "LYR-SEM0099]: 'A' is a C type without content")]
    [InlineData("fn f(): void { let v: ?A = null; }", "LYR-SEM0099]: 'A' is a C type without content")]
    [InlineData("fn f(): void { let w: A[] = []; }", "LYR-SEM0099]: 'A' is a C type without content")]
    [InlineData("extern \"C\" fn take(x: A): void;", "LYR-SEM0099]: 'A' is a C type without content")]
    [InlineData("fn f(p: *mut A): void { unsafe { let q = p[0]; } }", "LYR-SEM0099]")]
    [InlineData("fn f(p: *mut A): void { let n = p.x; }", "LYR-SEM0012]")]
    [InlineData("extern \"C\" { type B; fn b(p: *mut B): void; }\nfn f(p: *mut A): void { b(p); }", "LYR-SEM0001]")]
    [InlineData("import std.core { sizeOf };\nfn size<T>(p: *mut T): int { return sizeOf<T>(); }\nfn f(p: *mut A): void { let n = size(p); }",
        "LYR-SEM0099]: 'A' is a C type without content, and it has no size")]
    [InlineData("fn f(p: *mut A): void { unsafe { let v = p.read(); } }",
        "LYR-SEM0099]: 'Ptr.read' moves a 'A'")]
    [InlineData("fn f(p: *mut void): void { unsafe { let v = p.cast<A>().read(); } }",
        "LYR-SEM0099]: 'Ptr.read' moves a 'A'")]
    [InlineData("fn f<T>(p: *mut T): void { unsafe { let v = p[0]; } }\nfn g(p: *mut A): void { f(p); }",
        "LYR-SEM0099]: 'A' is a C type without content: nothing holds a value of it")]
    [InlineData("fn f<T>(p: *mut T): void { unsafe { p[0] = p[1]; } }\nfn g(p: *mut A): void { f(p); }",
        "LYR-SEM0099]: 'A' is a C type without content: nothing holds a value of it")]
    [InlineData("fn f<T>(p: *mut T): void { let a: T[] = []; }\nfn g(p: *mut A): void { f(p); }",
        "LYR-SEM0099]: 'A' is a C type without content: nothing holds a value of it")]
    [InlineData("fn f<T>(p: *mut T): void { var v: ?T = null; }\nfn g(p: *mut A): void { f(p); }",
        "LYR-SEM0099]: 'A' is a C type without content: nothing holds a value of it")]
    [InlineData("struct B<T> { x: ?T }\nfn f<T>(p: *mut T): void { let b = B<T> { x = null }; }\nfn g(p: *mut A): void { f(p); }",
        "LYR-SEM0099]: 'A' is a C type without content: nothing holds a value of it")]
    [InlineData("fn step<T>(p: *mut T): *mut T { unsafe { return p.offset(1); } }\nfn f(p: *mut A): void { let q = step(p); }",
        "LYR-SEM0099]: 'A' is a C type without content, and it has no size")]
    public void What_a_type_without_content_may_not_do_is_refused(string lyric, string message)
    {
        var dir = Program($$"""
            extern "C" {
                type A;
            }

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
    public void The_formatter_keeps_the_block()
    {
        const string written = """
            pub extern "C" {
                type sqlite3;
                fn open(): ?*mut sqlite3;
            }

            """;
        var dir = Program(written.Replace("    type", "  type   ") + "\nfn main(): void {\n}\n");
        try
        {
            var (exit, _, stderr) = Run("fmt", Path.Combine(dir, "src", "main.lyr"));
            Assert.True(exit == 0, stderr);
            Assert.Contains("    type sqlite3;\n    fn open()", File.ReadAllText(Path.Combine(dir, "src", "main.lyr")).Replace("\r\n", "\n"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
