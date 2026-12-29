namespace Lyric.Tests.Sema;

/// <summary>Operator conformances of types generic over a value, <c>const N: int</c>: the same
/// binding and the same duplicate check as for a type parameter.</summary>
public class ConstParameterOperatorTests
{
    private const string V = "struct V<const N: int> { a: float32 }\n";
    private static string Block(string target, string rhs, string body = "return this;", string generics = "<const N: int>", string outType = null!) =>
        $"extend{generics} {target} :: [Add<{rhs}>] {{ type Out = {outType ?? target}; fn add(o: {rhs}): {outType ?? target} {{ {body} }} }}\n";

    private static string Codes(string text)
    {
        var sm = new Lyric.Core.SourceManager();
        var de = new Lyric.Core.DiagnosticEngine(sm);
        var comp = new Lyric.Resolver.Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        var id = sm.AddVirtual("test.lyr", "import std.core { Add };\n" + text);
        comp.AddModule(new Lyric.Parsing.Parser(sm, id, de).ParseModule());
        Lyric.Sema.Semantics.Analyze(comp, comp.Resolve(), de);
        return string.Join("\n", de.Diagnostics.Where(d => d.Severity == Lyric.Core.Severity.Error).Select(d => d.Code + " " + d.Message));
    }

    private static readonly string Blocks = V
        + Block("V<N>", "V<N>") + Block("V<N>", "float32")
        + Block("float32", "V<N>", "return o;", outType: "V<N>");

    [Theory]
    [InlineData("fn f<const N: int>(v: V<N>): V<N> { return v + v; }")]
    [InlineData("fn f<const N: int>(v: V<N>, s: float32): V<N> { return v + s; }")]
    [InlineData("fn f<const N: int>(v: V<N>, s: float32): V<N> { return s + v; }")]
    [InlineData("fn f<const N: int>(v: V<N>): V<N> { return 2.0 + v; }")]
    [InlineData("fn f(v: V<4>): V<4> { return v + v; }")]
    [InlineData("fn f(v: V<4>, s: float32): V<4> { return v + s; }")]
    [InlineData("fn f(v: V<4>, s: float32): V<4> { return s + v; }")]
    [InlineData("fn f(v: V<4>): V<4> { return 2.0 + v; }")]
    public void The_operator_binds_the_length(string use) => Assert.Equal("", Codes(Blocks + use));

    [Fact]
    public void Fixed_beside_open_is_refused() => Assert.Contains("SEM0133", Codes(V
        + Block("float32", "V<4>", "return o;", "", "V<4>") + Block("float32", "V<N>", "return o;", outType: "V<N>")));

    [Fact]
    public void Two_fixed_lengths_are_two() => Assert.Equal("", Codes(V
        + Block("float32", "V<4>", "return o;", "", "V<4>") + Block("float32", "V<8>", "return o;", "", "V<8>")
        + "fn f(a: V<4>, b: V<8>, s: float32): void { let _ = s + a; let _ = s + b; let _ = 2.0 + b; }"));

    [Fact]
    public void An_array_length_that_is_a_parameter_may_meet_a_fixed_one() => Assert.Contains("SEM0133", Codes(V
        + Block("float32", "float32[4]", "return this;", "") + Block("float32", "float32[N]", "return this;")));
}
