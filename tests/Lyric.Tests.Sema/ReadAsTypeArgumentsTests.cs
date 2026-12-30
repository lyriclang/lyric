using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// <c>f(a &lt; b, c &gt; (d))</c> is a call of <c>a</c> with type arguments (spec 02 §7 rule 1).
/// Where <c>a</c> is nothing that is called, the message says how the text was read and offers the
/// parentheses, and the program with them in it checks.
/// </summary>
public class ReadAsTypeArgumentsTests
{
    private const string Head = "fn f(x: bool, y: bool): void { }\n";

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
    [InlineData("b", "2")]
    [InlineData("b[1]", "[2, 3]")]
    public void Two_comparisons_read_as_a_call_are_offered_their_parentheses(string right, string value)
    {
        var source = Head + $"fn g(): void {{ let a = 1; let b = {value}; let c = 3; let d = 4; f(a < {right}, c > (d)); }}";
        var read = Assert.Single(Errors(source), e => e.Code == "LYR-SEM0013");
        Assert.Contains("read as the type arguments of a call", read.Message);
        var fix = read.Notes!.Select(n => n.Fix).OfType<Replacement>().Single();
        Assert.Equal($"(a < {right})", fix.Text);
        Assert.Empty(Errors(source.Remove(fix.Span.Start, fix.Span.End - fix.Span.Start).Insert(fix.Span.Start, fix.Text)));
    }

    [Fact]
    public void One_type_argument_on_a_value_is_told_and_offered_no_edit()
    {
        var read = Assert.Single(Errors(Head + "fn g(): void { let x = 1; x<int>(2); }"));
        Assert.Contains("read as the type arguments of a call", read.Message);
        Assert.DoesNotContain(read.Notes!, n => n.Fix is not null);
    }

    [Fact]
    public void Behind_an_operator_no_edit_is_offered()
    {
        var read = Assert.Single(Errors(Head + "fn g(): void { let x = 0; let a = 1; let b = 2; let c = 3; let d = 4; f(x + a < b, c > (d)); }"),
            e => e.Code == "LYR-SEM0013");
        Assert.DoesNotContain(read.Notes!, n => n.Fix is not null);
    }

    [Fact]
    public void A_call_of_a_value_without_type_arguments_says_what_it_did() =>
        Assert.Equal("'int' is not callable",
            Assert.Single(Errors(Head + "fn g(): void { let x = 1; x(2); }")).Message);
}
