using Lyric.Core;
using Lyric.Formatting;

namespace Lyric.Tests.Formatting;

/// <summary>
/// The formatter on Lyric 5's constructs: source in, formatted source out, each case checked for
/// idempotence. A formatted case is its own golden — it comes back unchanged.
/// </summary>
public class Lyric5FormatterTests
{
    private static string Format(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("<test>", source);
        var de = new DiagnosticEngine(sm);
        var formatted = Formatter.Format(sm, id, de);

        Assert.False(de.HasErrors, "the test source did not parse");
        Assert.NotNull(formatted);

        var sm2 = new SourceManager();
        var id2 = sm2.AddVirtual("<test2>", formatted);
        Assert.Equal(formatted, Formatter.Format(sm2, id2, new DiagnosticEngine(sm2)));
        return formatted;
    }

    private static void Keeps(string formatted) => Assert.Equal(formatted, Format(formatted));

    [Fact]
    public void Pointer_types_are_written_as_they_bind()
    {
        Keeps("""
            extern "C" fn f(a: *int, b: *mut int, c: ?*int, d: **mut int): *uint8[16];

            fn g(a: (*uint8)[16], b: *?int, c: (*mut int)[], d: ?(*int)[]): void {
                let x = make<*int>();
                let y = a as *mut uint8;
            }

            """);
        Assert.Contains("*mut int", Format("fn f(a: *  mut   int): void {}\n"));
    }

    [Fact]
    public void A_long_chain_of_interfaces_puts_one_to_a_line()
    {
        Keeps("""
            interface Equatable { }

            struct Short :: [Equatable] {
                n: int,
            }

            struct Wide :: Equatable
                & Ordered
                & TotalOrder
                & Hashable
                & Display
                & Debug
                & Encode
                & Decode
                & Default
                & Clone
                & Copy
            {
                n: int,
            }

            struct Two :: Equatable & Ordered {
                n: int,
            }

            """);
    }

    [Fact]
    public void Block_scoped_imports_format_cleanly_and_idempotently()
    {
        Keeps("""
            fn main(): void {
                import std.math;
                import std.io { println, print as p };
                {
                    import self.helpers { sub { Item, self } };
                    let _ = Item;
                }
            }

            """);
    }

    [Fact]
    public void A_variant_keeps_the_integer_it_is_given()
    {
        Keeps("""
            @Layout(C)
            enum Mode {
                Read = 1,
                Write = 0x2,
                Back = -1,
                After,
            }

            """);
    }

    [Fact]
    public void A_broken_if_expression_puts_its_else_one_level_in()
    {
        Assert.Equal("""
            fn f(took: int, n: int): int {
                let budgetedPace = if (took > 0) ((n as float) * 120000000.0 / (took as float)) as int
                    else n * 100;
                return budgetedPace;
            }

            """, Format("fn f(took: int, n: int): int { let budgetedPace = if (took > 0) ((n as float) * 120000000.0 / (took as float)) as int else n * 100; return budgetedPace; }"));
    }

    [Fact]
    public void Written_parentheses_stay_and_none_are_added()
    {
        Assert.Equal("""
            fn f(a: bool, b: bool, c: bool, x: int): int {
                let k = (a && b) && c;
                let m = ((x * 2)) + (x);
                return (m + 1) * 2;
            }

            """, Format("fn f(a: bool, b: bool, c: bool, x: int): int { let k = (a && b) && c; let m = ((x*2)) + (x); return (m+1)*2; }"));
    }

    [Fact]
    public void An_attribute_put_on_its_own_line_brings_no_blank_line_on_the_next_pass()
    {
        // Format checks the second pass: the attribute's own line must not read as a gap
        Assert.Equal("""
            struct Child {
                n: int,
                @Keep
                parent: int,
            }

            enum Shape {
                @Wire(1)
                Dot,
                @Wire(2)
                Box,
            }

            """, Format("struct Child { n: int, @Keep parent: int, }\n\nenum Shape { @Wire(1) Dot, @Wire(2) Box }"));
    }

    [Fact]
    public void Attributes_stay_on_every_declaration_two_as_a_group()
    {
        Keeps("""
            @[NoInline, MustUse]
            fn pick(): int {
                return 1;
            }

            @Tag("iface")
            interface Greets {
                fn greet(): string;
            }

            struct S {
                @Level(3)
                a: int,
            }

            """);
    }

    [Fact]
    public void The_module_head_takes_the_group_and_its_header_names_nothing()
    {
        Assert.Equal("""
            @[A, B]
            module;

            fn f(): void { }

            """.Replace("\r\n", "\n"), Format("@A\n@B\nmodule;\n\nfn f(): void { }\n").Replace("\r\n", "\n"));
    }

    [Fact]
    public void Inline_keeps_its_place_among_the_words_before_fn()
    {
        Keeps("""
            extern "C" inline fn abs(x: int32): int32;

            inline fn twice(x: int): int {
                return x * 2;
            }

            """);
    }

    [Fact]
    public void Comptime_if_and_for_keep_their_word_and_an_else_if_does_not_repeat_it()
    {
        Keeps("""
            fn f<T>(): string {
                var out = "";
                comptime for (f in fields<T>()) {
                    out += f.name;
                }
                comptime if (size<T>() > 16) {
                    out += "big";
                } else if (size<T>() > 8) {
                    out += "medium";
                } else {
                    out += "small";
                }
                return out;
            }

            fn g(): int {
                return comptime if (1 < 2) 1 else 2;
            }

            """);
    }

    [Fact]
    public void A_local_function_is_written_as_a_function()
    {
        Keeps("""
            fn main(): void {
                fn fact(n: int): int {
                    return if (n <= 1) 1 else n * fact(n - 1);
                }
                let _ = fact(5);
            }

            """);
    }

    [Fact]
    public void A_field_and_a_payload_by_their_info_and_an_initializer_by_rounds()
    {
        Keeps("""
            fn same<T>(a: T, b: T): bool {
                comptime for (f in fields<T>()) {
                    if (!(a.[f] == b.[f])) {
                        return false;
                    }
                }
                return true;
            }

            fn copy<T>(a: T): T {
                return T { comptime for (f in fields<T>()) [f] = a.[f] };
            }

            """);
    }

    [Fact]
    public void An_enums_type_arguments_stand_before_its_variant()
    {
        Keeps("""
            enum Ev<T> {
                Hit { v: T },
            }

            fn hit<T>(v: T): Ev<T> {
                return Ev<T>.Hit { v = v };
            }

            """);
    }

    [Fact]
    public void A_lambda_does_not_see_the_labels_of_the_loops_around_it()
    {
        Keeps("""
            fn main(): void {
                outer: for (i in 0..3) {
                    let f = () => loop {
                        break outer;
                    };
                }
            }

            """);
    }

    /// <summary>A last lambda with a block hugs the parentheses — after other arguments, as a
    /// method's, as a value — and its comments stay; the form comes back unchanged.</summary>
    [Fact]
    public void A_last_lambda_with_a_block_hugs_the_parentheses()
    {
        Keeps("""
            fn each(f: fn(int) -> void): void {
                f(1);
            }

            fn fold(start: int, f: fn(int, int) -> int): int {
                return f(start, 2);
            }

            fn main(): void {
                each((x) => {
                    // the comment stays
                    let _ = x;
                });
                let total = fold(10, (acc, x) => {
                    let s = acc + x;
                    return s * 2;
                });
                let _ = total;
            }

            """);
    }

    /// <summary>Written the old way, one argument to a line, the lambda comes back hugged.</summary>
    [Fact]
    public void A_lambda_put_on_its_own_lines_comes_back_hugged()
    {
        var formatted = Format("""
            fn fold(start: int, f: fn(int, int) -> int): int {
                return f(start, 2);
            }

            fn main(): void {
                let total = fold(
                    10,
                    (acc, x) => {
                        return acc + x;
                    }
                );
                let _ = total;
            }
            """);
        Assert.Contains("    let total = fold(10, (acc, x) => {\n        return acc + x;\n    });\n", formatted);
    }

    /// <summary>Where what stands before the block does not fit on the line, the arguments go one
    /// to a line as before; a lambda whose body is an expression is never hugged.</summary>
    [Fact]
    public void A_lambda_is_not_hugged_where_its_lead_does_not_fit_or_it_has_no_block()
    {
        Keeps("""
            fn fold(start: int, f: fn(int, int) -> int): int {
                return f(start, 2);
            }

            fn main(): void {
                let total = fold(
                    10000000000000 + 20000000000000 + 30000000000000 + 40000000000000 + 50000000000000,
                    (acc, x) => {
                        return acc + x;
                    }
                );
                let doubled = fold(1, (acc, x) => acc + x * 2);
                let _ = total + doubled;
            }

            """);
    }

    [Fact]
    public void An_if_with_block_branches_is_an_operand_without_parentheses()
    {
        Keeps("""
            fn f(c: bool): int {
                let whole = if (c) {
                    1
                } else {
                    2
                } + 3;
                return whole;
            }

            """);
    }

    /// <summary>A chain of calls too long for its line breaks before each dot, one call to a line;
    /// it broke inside each call's parentheses instead, every argument on a line of its own.</summary>
    [Fact]
    public void A_long_chain_of_calls_puts_one_call_to_a_line()
    {
        Assert.Equal("""
            fn main(): void {
                let lib = build.cLibrary("raylib")
                    .sources(["rcore.c", "rshapes.c", "rtextures.c", "rtext.c"])
                    .define("PLATFORM_DESKTOP", "1")
                    .include("src/external/glfw/include");
                let ys = this.items
                    .values()
                    .map { it * 2 }
                    .filter { it > 2 }
                    .map { it + 1000000000 }
                    .filter { it > 300000 }
                    .toList().length;
            }

            """, Format("""
            fn main(): void {
                let lib = build.cLibrary("raylib").sources(["rcore.c", "rshapes.c", "rtextures.c", "rtext.c"]).define("PLATFORM_DESKTOP", "1").include("src/external/glfw/include");
                let ys = this.items.values().map { it * 2 }.filter { it > 2 }.map { it + 1000000000 }.filter { it > 300000 }.toList().length;
            }

            """));
    }

    /// <summary>What fits stays on its line, and so does a long call with one call before it: its
    /// arguments break, as any call's.</summary>
    [Fact]
    public void A_chain_that_fits_or_has_one_call_after_its_receiver_keeps_its_line()
    {
        Keeps("""
            fn main(): void {
                let short = [1, 2].iter().map((x) => x).toList();
                let one = names.iter().sortedBy(
                    (a: (int, string), b: (int, string)) => a.0.totalCompare(b.0) + a.0.totalCompare(b.0)
                );
                let kept = (xs.iter().map((x) => x)).toList();
            }

            """);
    }

    [Fact]
    public void Grouped_import_trees_format_and_preserve_multiline_idempotently()
    {
        Keeps("""
            import std { fs, io { eprintln, println } };
            import self.helpers {
                greet,
                math { add, self as m },
                self,
            };

            """);

        Assert.Equal("""
            import a.b { c, d { E, F as G }, self };

            """, Format("import   a.b  {  c , d { E ,  F  as  G } , self  } ;"));
    }
}
