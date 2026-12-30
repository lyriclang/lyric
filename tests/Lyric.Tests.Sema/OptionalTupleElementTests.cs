using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// <c>t?.0</c>: an element of the tuple an optional holds, under the rules <c>?.</c> has for a
/// field (spec 03 §3.3).
/// </summary>
public class OptionalTupleElementTests
{
    private static List<Diagnostic> Errors(string source)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        comp.AddModule(new Parser(sm, sm.AddVirtual("test.lyr", source), de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de.Diagnostics.Where(d => d.Severity == Severity.Error).ToList();
    }

    [Theory]
    [InlineData("?(int, string)", "let x: ?int = t?.0; let y: ?string = t?.1;")]
    [InlineData("?(?int, int)", "let x: ?int = t?.0;")]
    [InlineData("?(x: int, y: int)", "let a: ?int = t?.0; let b: ?int = t?.y;")]
    [InlineData("?((int, int), int)", "let x: ?int = t?.0?.1;")]
    public void An_element_is_read_through_the_optional(string type, string body) =>
        Assert.Empty(Errors($"fn g(t: {type}): void {{ {body} }}"));

    [Theory]
    [InlineData("let x = t?.2;", "LYR-SEM0012")]
    [InlineData("t?.0 = 3;", "LYR-SEM0019")]
    public void What_a_field_refuses_an_element_refuses(string body, string code) =>
        Assert.Contains(Errors($"fn g(t: ?(int, int)): void {{ {body} }}"), d => d.Code == code);

    [Theory]
    [InlineData("t?.0.1")]
    [InlineData("t?.0.0")]
    public void A_plain_dot_behind_it_asks_an_optional_as_behind_a_field(string read) =>
        Assert.NotEmpty(Errors($"fn g(t: ?((int, int), int)): void {{ let x = {read}; }}"));
}
