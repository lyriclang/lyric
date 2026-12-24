using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A module-level binding is typed against its annotation as a local one is: the literal takes
/// the element type the annotation expects, the way it does in <c>let xs: float32[] = [0.5];</c>
/// inside a function.
/// </summary>
public class ModuleBindingExpectationTests
{
    private static Diagnostic[] Errors(string program)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", program);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de.Diagnostics.Where(d => d.Severity == Severity.Error).ToArray();
    }

    [Theory]
    [InlineData("float32[]", "[0.5]")]
    [InlineData("uint8[]", "[1, 2, 3]")]
    [InlineData("int16[][]", "[[1], [2, 3]]")]
    [InlineData("(int8, float32)", "(1, 2.5)")]
    [InlineData("?uint16", "7")]
    [InlineData("int[4]", "[1, 2, 3, 4]")]
    [InlineData("uint8[2][2]", "[[1, 2], [3, 4]]")]
    public void A_module_binding_takes_its_literal_from_the_annotation(string type, string value)
    {
        foreach (var keyword in new[] { "let", "var" })
        {
            var errors = Errors($"{keyword} g: {type} = {value};\nfn main(): void {{ }}\n");
            Assert.True(errors.Length == 0, string.Join("\n", errors.Select(e => e.Code + ": " + e.Message)));
        }
    }

    [Fact]
    public void A_module_binding_still_refuses_what_does_not_fit()
    {
        var errors = Errors("let g: uint8[] = [1, 300];\nfn main(): void { }\n");
        Assert.Single(errors);
        Assert.Equal("LYR-SEM0001", errors[0].Code);
    }
}
