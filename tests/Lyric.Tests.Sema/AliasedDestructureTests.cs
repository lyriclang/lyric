using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// A struct imported under another name destructures under it. Whether the pattern can fail is a
/// question about the struct it names, not about the spelling: <c>let Q { x } = v</c> over a
/// <c>P</c> imported as <c>Q</c> cannot fail, and was refused as if it could.
/// </summary>
public class AliasedDestructureTests
{
    private static DiagnosticEngine Check(string shapes, string main)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("shapes.lyr", shapes), de).ParseModule(), "shapes");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", main), de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    private static string Errors(DiagnosticEngine de) =>
        string.Join("; ", de.Diagnostics.Where(d => d.Severity == Severity.Error).Select(d => $"{d.Code}: {d.Message}"));

    private const string Shapes = "pub struct P { pub x: int, }\n";

    [Fact]
    public void A_let_destructure_through_an_alias_needs_no_else()
    {
        var de = Check(Shapes,
            "import shapes { P as Q };\n\n"
            + "fn f(v: Q): int {\n    let Q { x } = v;\n    return x;\n}\n");

        Assert.False(de.HasErrors, Errors(de));
    }

    [Fact]
    public void A_let_destructure_that_can_fail_still_needs_its_else()
    {
        var de = Check(Shapes,
            "import shapes { P as Q };\n\n"
            + "fn f(v: Q): int {\n    let Q { x = 0 } = v;\n    return 1;\n}\n");

        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-SEM0098");
    }
}
