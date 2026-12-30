using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// The type a position expects reaches an unsuffixed literal behind <c>comptime</c> and at the end
/// of a value block (spec 03 §1.2 rule 1). Where nothing expects a type, such a value keeps the
/// type it has on its own.
/// </summary>
public class ExpectedTypeThroughComptimeTests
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
    [InlineData("let x: float32 = comptime { 1.0 };")]
    [InlineData("let x: float32 = comptime 1.0;")]
    [InlineData("let x: float32 = comptime -1.0;")]
    [InlineData("let x: float32 = comptime (1.0 + 2.0);")]
    [InlineData("let x: int8 = comptime { let n = 2; 100 };")]
    [InlineData("let x: ?uint8 = comptime { 7 };")]
    [InlineData("let x: float = comptime { 1 };")]
    [InlineData("let x: float32 = comptime { comptime { 1.0 } };")]
    [InlineData("let x: float32 = if (true) { 1.0 } else { 2.0 };")]
    [InlineData("let x: float32 = comptime { if (true) { 1.0 } else { 2.0 } };")]
    [InlineData("let x: int8 = match (1) { 1 => { 3 }, _ => { 4 } };")]
    public void A_literal_there_takes_the_expected_type(string body) =>
        Assert.Empty(Errors($"fn g(): void {{ {body} let _ = x; }}"));

    [Theory]
    [InlineData("fn f(x: float32): void { }\nfn g(): void { f(comptime { 1.0 }); }")]
    [InlineData("fn f(): float32 { return comptime { 1.0 }; }")]
    [InlineData("const C: float32 = comptime { 1.0 };")]
    [InlineData("let D: float32 = comptime { 1.0 };")]
    [InlineData("struct P { x: float32, }\nfn g(): void { let _ = P { x = comptime 1.0 }; }")]
    public void So_does_one_in_an_argument_a_return_a_constant_and_a_field(string program) =>
        Assert.Empty(Errors(program));

    [Theory]
    // the tail is no literal
    [InlineData("let x: float32 = comptime { let v = 1.0; v };")]
    // a literal that does not fit stays refused
    [InlineData("let x: uint8 = comptime { 300 };")]
    [InlineData("let x: int = comptime { 1.5 };")]
    public void What_would_not_stand_there_is_still_refused(string body) =>
        Assert.Equal("LYR-SEM0001", Assert.Single(Errors($"fn g(): void {{ {body} let _ = x; }}")).Code);

    [Fact]
    public void Without_an_expected_type_the_value_keeps_its_own()
    {
        // beside an 'int8' arm the block's literal does not narrow: it stays an 'int', and the arms differ
        var errors = Errors(
            "fn g(c: bool, small: int8): void { let z = if (c) { small } else { 1 }; let y: int8 = z; let _ = y; }");
        Assert.Equal("LYR-SEM0016", Assert.Single(errors).Code);
    }
}
