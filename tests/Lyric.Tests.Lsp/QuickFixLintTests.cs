namespace Lyric.Tests.Lsp;

/// <summary>The lints whose help is one edit: a loop that says what it is, a condition that says what it does.</summary>
public sealed partial class CodeActionTests
{
    [Fact]
    public async Task A_while_true_is_offered_as_a_loop_and_applied_by_fix_all()
    {
        var program = "@Warn(\"loop-instead-of-while-true\")\nfn main(): void { var n = 0; while (true) { n += 1; if (n > 3) { break; } } }\n";
        var (after, action) = await Repaired(program, "LYR-SEM0219", t => t == "write 'loop { … }'");
        Assert.Equal("@Warn(\"loop-instead-of-while-true\")\nfn main(): void { var n = 0; loop { n += 1; if (n > 3) { break; } } }\n", after);
        Assert.True(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task A_while_with_a_condition_has_no_finding_and_no_loop_to_offer()
    {
        var (diagnostics, actions) = await ActionsFor("fn main(): void { var n = 0; while (n < 3) { n += 1; } }\n");
        Assert.DoesNotContain("LYR-SEM0219", CodesOf(diagnostics));
        Assert.DoesNotContain(actions, a => TitleOf(a).StartsWith("write 'loop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_assignment_for_a_condition_is_offered_the_comparison()
    {
        var (after, action) = await Repaired("fn main(): void { var a = true; let b = false; if (a = b) { a = b; } }\n",
            "LYR-SEM0202", t => t == "write '==' to compare");
        Assert.Contains("if (a == b)", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task An_assignment_for_a_condition_is_offered_the_double_parentheses_that_say_it_is_meant()
    {
        var (after, _) = await Repaired("fn main(): void { var a = true; let b = false; if (a = b) { a = b; } }\n",
            "LYR-SEM0202", t => t == "write '((…))' to assign on purpose");
        Assert.Contains("if ((a = b))", after);
    }

    [Fact]
    public async Task A_condition_in_double_parentheses_has_no_finding()
    {
        var (diagnostics, _) = await ActionsFor("fn main(): void { var a = true; let b = false; if ((a = b)) { a = b; } }\n");
        Assert.DoesNotContain("LYR-SEM0202", CodesOf(diagnostics));
    }
}
