using Lyric.Lsp.Analysis;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The repairs of syntax the parser and the lexer refuse and name in words: each is a single edit with
/// the span of what was written, applied here to the program it is offered for and checked again.
/// </summary>
public sealed partial class CodeActionTests
{
    [Fact]
    public async Task A_statement_for_a_body_is_offered_in_braces()
    {
        var (after, action) = await Repaired("fn f(b: bool): int { if (b) return 1; return 2; }\nfn main(): void { let _ = f(true); }\n",
            "LYR-PAR0017", t => t == "write it in braces");
        Assert.StartsWith("fn f(b: bool): int { if (b) { return 1; } return 2; }", after);
        Assert.True(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task A_body_that_is_not_a_statement_is_offered_no_braces()
    {
        // what follows the condition does not read as one statement: the braces would not make it one
        await NotOffered("fn f(b: bool): int { if (b) return +; return 2; }\n", "LYR-PAR0017", t => t == "write it in braces");
    }

    [Fact]
    public async Task An_else_without_a_block_is_offered_in_braces()
    {
        var (after, _) = await Repaired("fn f(b: bool): int { if (b) { return 1; } else return 2; }\nfn main(): void { let _ = f(true); }\n",
            "LYR-PAR0017", t => t == "write it in braces");
        Assert.Contains("else { return 2; }", after);
    }

    [Fact]
    public async Task A_float_with_nothing_after_its_point_is_offered_the_zero()
    {
        var (after, _) = await Repaired("fn main(): void { let x = 1.; let _ = x; }\n", "LYR-LEX0016", t => t == "write '1.0'");
        Assert.Equal("fn main(): void { let x = 1.0; let _ = x; }\n", after);
    }

    [Fact]
    public async Task A_float_with_nothing_before_its_point_is_offered_the_zero()
    {
        var (after, _) = await Repaired("fn main(): void { let x = .5; let _ = x; }\n", "LYR-LEX0016", t => t == "write '0.5'");
        Assert.Equal("fn main(): void { let x = 0.5; let _ = x; }\n", after);
    }

    [Fact]
    public async Task A_member_of_an_integer_is_no_float_and_has_no_finding()
    {
        var (diagnostics, _) = await ActionsFor("fn main(): void { let n = 3.show(); let _ = n; }\n");
        Assert.DoesNotContain("LYR-LEX0016", CodesOf(diagnostics));
    }

    [Fact]
    public async Task Several_thrown_types_are_offered_as_the_list()
    {
        var (after, _) = await Repaired("fn f(): void throws ParseError, Error { }\nfn main(): void { }\n",
            "LYR-PAR0049", t => t == "write the list");
        Assert.StartsWith("fn f(): void throws [ParseError, Error] { }", after);
    }

    [Fact]
    public async Task Several_caught_types_after_a_colon_are_offered_as_the_set_form()
    {
        var (after, _) = await Repaired(
            "fn f(): void throws [ParseError, Error] { }\nfn main(): void { try { try f(); } catch (e: ParseError, Error) { let _ = e; } }\n",
            "LYR-PAR0049", t => t == "write the list");
        Assert.Contains("catch (e in [ParseError, Error])", after);
    }

    [Fact]
    public async Task Several_caught_types_after_in_are_offered_the_brackets()
    {
        var (after, _) = await Repaired(
            "fn f(): void throws [ParseError, Error] { }\nfn main(): void { try { try f(); } catch (e in ParseError, Error) { let _ = e; } }\n",
            "LYR-PAR0049", t => t == "write the list");
        Assert.Contains("catch (e in [ParseError, Error])", after);
    }

    [Fact]
    public async Task Inline_before_static_is_offered_the_order_the_language_has()
    {
        var (after, _) = await Repaired(
            "struct S { x: int, inline static fn make(): S { return S { x = 1 }; } }\nfn main(): void { let _ = S.make(); }\n",
            "LYR-PAR0032", t => t == "write 'static inline'");
        Assert.Contains("static inline fn make()", after);
    }
}
