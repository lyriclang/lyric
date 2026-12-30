using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>A question whether a type conforms to an interface walks the blocks that can give it and
/// no others: counted in steps, so that the price of a module full of blocks on a scalar — std.simd's
/// — does not come back.</summary>
public class ConformanceSearchTests
{
    private static int Walks(int unrelatedBlocks, int questions)
    {
        var text = "import std.core { Add };\ninterface Marker {}\nfn ask<T :: [Marker]>(x: T): void {}\n"
            + string.Concat(Enumerable.Range(0, unrelatedBlocks).Select(i =>
                $"struct S{i} {{ x: int }}\nextend int :: Add<S{i}> {{ type Out = int; fn add(rhs: S{i}): int {{ return this; }} }}\n"))
            // the block that answers stands last: the search passes all the others first
            + "extend int :: Marker {}\n" + "fn main(): void {\n" + string.Concat(Enumerable.Repeat("    ask(1);\n", questions)) + "}\n";
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = Library.Loader(sm, de) };
        comp.AddModule(new Parser(sm, sm.AddVirtual("test.lyr", text), de).ParseModule());
        var types = Semantics.Analyze(comp, comp.Resolve(), de);
        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
        return types.InterfaceWalks;
    }

    [Fact]
    public void A_question_costs_the_same_beside_blocks_that_cannot_answer_it()
    {
        var besideOne = Walks(1, 10) - Walks(1, 0);
        var besideTwenty = Walks(20, 10) - Walks(20, 0);
        Assert.True(besideOne > 0);
        Assert.Equal(besideOne, besideTwenty);
    }
}
