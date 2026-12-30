using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary><c>foreign-conformance</c> (03 M4-5): another package's type to another package's
/// interface, unless a type of the block's own package stands in the interface's argument — no other
/// package can write that block.</summary>
public class ForeignConformanceTests
{
    private static bool Warns(string block)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        var id = sm.AddVirtual("test.lyr", "import std.core { Add };\nstruct V { a: int }\ntype Text = string;\ntype Mine = V;\n" + block);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
        return de.Diagnostics.Any(d => d.Code == "LYR-SEM0211");
    }

    private static string Block(string argument, string generics = "", string outType = "float32") =>
        $"extend{generics} float32 :: [Add<{argument}>] {{ type Out = {outType}; fn add(rhs: {argument.Split(", Out")[0]}): {outType} {{ panic(\"\"); }} }}\n";

    [Theory]
    [InlineData("V")]
    [InlineData("Mine")]
    [InlineData("V[]")]
    [InlineData("?V")]
    [InlineData("(int, V)")]
    [InlineData("Slice<V>")]
    public void A_type_of_the_own_package_in_the_argument_is_enough(string argument) =>
        Assert.False(Warns(Block(argument)));

    [Theory]
    [InlineData("string")]
    [InlineData("Text")]
    [InlineData("int[]")]
    public void Foreign_arguments_are_still_said(string argument) =>
        Assert.True(Warns(Block(argument)));

    [Fact]
    public void A_parameter_of_the_block_is_no_type_of_the_package() =>
        Assert.True(Warns(Block("Slice<T>", "<T>")));

    [Fact]
    public void An_own_type_as_the_result_alone_is_not_enough() =>
        Assert.True(Warns("extend float32 :: [Add<string, Out = V>] { type Out = V; fn add(rhs: string): V { return V { a = 1 }; } }\n"));
}
