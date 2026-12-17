using Lyric.Compiler;
using Lyric.Lsp.Documents;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The start of a statement is completed from the scope whatever the function around it returns:
/// a function that returns a struct has a body between braces too, and those are no literal of
/// that struct. Fields are offered only inside a literal's own braces and after <c>with</c>.
///
/// <para>Each case runs with and without the package seed and compares the answers.</para>
/// </summary>
public sealed partial class PackageSeedTests
{
    private const string BuilderHead =
        "struct Point { x: int, y: int, }\n\n"
        + "fn helper(): int { return 1; }\n\n";

    private const string BuilderTail = "\nfn main(): int { let _ = make(); let _ = helper(); return 0; }\n";

    private (Answer Plain, Answer Seeded) AtMarker(string makeBody, string parameters = "")
    {
        var saved = BuilderHead + $"fn make({parameters}): Point {{\n    return Point {{ x = 1, y = 2 }};\n}}\n" + BuilderTail;
        Write("main", saved);
        var (package, unit) = Analyse();
        Assert.True(package.Ok, string.Join("\n", package.Diagnostics.SortedSnapshot().Select(d => d.Code)));
        return Both(package, unit, "main", BuilderHead + $"fn make({parameters}): Point {{\n{makeBody}}}\n" + BuilderTail);
    }

    private static void AssertScope((Answer Plain, Answer Seeded) answers)
    {
        foreach (var answer in new[] { answers.Plain, answers.Seeded })
        {
            var labels = Labels(answer);
            Assert.Contains("helper", labels);
            Assert.Contains("make", labels);
            Assert.Contains("Point", labels);
            Assert.DoesNotContain("x", labels);
            Assert.DoesNotContain("y", labels);
        }

        Assert.Equal(Shown(answers.Plain), Shown(answers.Seeded));
    }

    [Fact]
    public void The_first_statement_of_a_struct_returning_function_is_completed_from_the_scope()
        => AssertScope(AtMarker("    he$\n    return Point { x = 1, y = 2 };\n"));

    [Fact]
    public void A_middle_statement_of_a_struct_returning_function_is_completed_from_the_scope()
        => AssertScope(AtMarker("    let a = 1;\n    he$\n    let b = 2;\n    return Point { x = a, y = b };\n"));

    [Fact]
    public void The_last_statement_of_a_struct_returning_function_is_completed_from_the_scope()
        => AssertScope(AtMarker("    let a = 1;\n    he$\n"));

    [Fact]
    public void An_empty_statement_position_is_completed_from_the_scope()
        => AssertScope(AtMarker("    $\n    return Point { x = 1, y = 2 };\n"));

    [Fact]
    public void A_nested_block_of_a_struct_returning_function_is_completed_from_the_scope()
        => AssertScope(AtMarker("    if (true) {\n        he$\n    }\n    return Point { x = 1, y = 2 };\n"));

    [Fact]
    public void A_lambda_body_in_a_struct_returning_function_is_completed_from_the_scope()
        => AssertScope(AtMarker("    let f = { (n: int) =>\n        he$\n        return n;\n    };\n    return Point { x = f(1), y = 2 };\n"));

    [Fact]
    public void A_loop_body_in_a_struct_returning_function_is_completed_from_the_scope()
        => AssertScope(AtMarker("    for (i in 0..3) {\n        he$\n    }\n    return Point { x = 1, y = 2 };\n"));

    [Fact]
    public void The_inside_of_a_literal_still_offers_the_fields()
    {
        var (plain, seeded) = AtMarker("    return Point { $ };\n");
        foreach (var answer in new[] { plain, seeded })
        {
            var labels = Labels(answer);
            Assert.Contains("x", labels);
            Assert.Contains("y", labels);
            Assert.DoesNotContain("helper", labels);
        }
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    [Fact]
    public void A_literal_in_a_statement_offers_the_fields_it_has_not_written()
    {
        var (plain, seeded) = AtMarker("    let a = 1;\n    return Point { x = a, $ };\n");
        foreach (var answer in new[] { plain, seeded })
        {
            var labels = Labels(answer);
            Assert.Contains("y", labels);
            Assert.DoesNotContain("x", labels);
            Assert.DoesNotContain("helper", labels);
        }
    }

    [Fact]
    public void After_with_the_fields_are_offered()
    {
        var (plain, seeded) = AtMarker("    let p = Point { x = 1, y = 2 };\n    return p with { $ };\n");
        foreach (var answer in new[] { plain, seeded })
        {
            var labels = Labels(answer);
            Assert.Contains("x", labels);
            Assert.Contains("y", labels);
            Assert.DoesNotContain("helper", labels);
        }
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    [Fact]
    public void A_value_position_after_a_literal_field_name_is_completed_from_the_scope()
    {
        var (plain, seeded) = AtMarker("    return Point { x = he$, y = 2 };\n");
        foreach (var answer in new[] { plain, seeded })
            Assert.Contains("helper", Labels(answer));
    }
}
