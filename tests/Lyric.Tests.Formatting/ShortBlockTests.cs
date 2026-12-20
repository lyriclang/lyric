using Lyric.Core;
using Lyric.Formatting;

namespace Lyric.Tests.Formatting;

/// <summary>
/// The short-block rule (design 08 FM1): a block of a control-flow statement holding exactly one
/// <c>return</c>, <c>break</c>, <c>continue</c> or <c>throw</c> stays on one line when it was
/// written on one line and fits the width; what was written on several lines stays so, and the
/// formatter never joins lines. Function and lambda bodies are not covered.
/// </summary>
public class ShortBlockTests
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
    public void A_one_line_block_of_each_kind_stays_where_a_control_statement_has_it()
    {
        Keeps("""
            fn f(x: ?int, n: int): int {
                if (x == null) { return 0; }
                if (n > 1) { return 1; } else { return 2; }
                while (n > 0) { break; }
                for (i in 0..n) { continue; }
                do { continue; } while (n > 0);
                match (n) {
                    0 => { return 5; }
                    _ => { throw Boom(); }
                }
                let y = x else { return 3; };
                return 4;
            }

            """);
    }

    [Fact]
    public void A_block_written_on_several_lines_stays_so()
    {
        Keeps("""
            fn f(x: ?int): int {
                if (x == null) {
                    return 0;
                }
                return 1;
            }

            """);
    }

    [Fact]
    public void Only_the_branch_written_short_stays_short()
    {
        Keeps("""
            fn f(n: int): int {
                if (n > 1) { return 1; } else {
                    log(n);
                    return 2;
                }
            }

            """);
        Keeps("""
            fn f(n: int): int {
                if (n > 1) {
                    log(n);
                    return 1;
                } else { return 2; }
            }

            """);
    }

    [Fact]
    public void A_comment_in_the_block_makes_it_several_lines()
    {
        Assert.Equal("""
            fn f(n: int): int {
                if (n > 1) {
                    return 1; // why
                }
                if (n > 2) {
                    /* why */
                    return 1;
                }
                return 0;
            }

            """, Format("""
            fn f(n: int): int {
                if (n > 1) { return 1; // why
                }
                if (n > 2) { /* why */ return 1; }
                return 0;
            }
            """));
    }

    [Fact]
    public void A_comment_behind_the_block_stays_behind_it()
    {
        Keeps("""
            fn f(n: int): int {
                if (n > 1) { return 1; } // why
                return 0;
            }

            """);
    }

    [Fact]
    public void A_block_that_does_not_fit_the_width_breaks()
    {
        var fits = new string('a', 77);   // the line is exactly 100 wide
        var wide = new string('a', 78);   // 101
        Keeps($$"""
            fn f(c: bool): int {
                if (c) { return {{fits}}; }
                return 0;
            }

            """);
        Assert.Equal($$"""
            fn f(c: bool): int {
                if (c) {
                    return {{wide}};
                }
                return 0;
            }

            """, Format($$"""
            fn f(c: bool): int {
                if (c) { return {{wide}}; }
                return 0;
            }
            """));
    }

    [Fact]
    public void Nested_one_liners_keep_the_inner_one_and_expand_the_outer()
    {
        Assert.Equal("""
            fn f(a: bool, b: bool): void {
                if (a) {
                    if (b) { return; }
                }
            }

            """, Format("""
            fn f(a: bool, b: bool): void {
                if (a) { if (b) { return; } }
            }
            """));
    }

    [Fact]
    public void Function_and_lambda_bodies_are_not_covered()
    {
        Assert.Equal("""
            fn g(): int {
                return 1;
            }

            fn h(): int {
                let k = (x: int) => {
                    return x;
                };
                return k(1);
            }

            """, Format("""
            fn g(): int { return 1; }

            fn h(): int {
                let k = (x: int) => { return x; };
                return k(1);
            }
            """));
    }

    [Fact]
    public void Two_statements_are_several_lines_and_an_empty_block_stays_empty()
    {
        Assert.Equal("""
            fn f(n: int): int {
                if (n > 1) {
                    log(n);
                    return 1;
                }
                if (n > 2) { }
                return 0;
            }

            """, Format("""
            fn f(n: int): int {
                if (n > 1) { log(n); return 1; }
                if (n > 2) { }
                return 0;
            }
            """));
    }
}
