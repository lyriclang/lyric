using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;

namespace Lyric.Tests.Parsing;

/// <summary>What the parser says a tree may hold, so that a walk for it can be left out.</summary>
public class ModuleFlagTests
{
    private static Module Parse(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        return new Parser(sm, id, new DiagnosticEngine(sm)).ParseModule();
    }

    [Theory]
    [InlineData("fn f(): int[4] { let a: int[4] = [0] * 4; return a; }", false, false)]
    [InlineData("const n = 4;", true, false)]
    [InlineData("struct S { const n = 4; }", true, false)]
    [InlineData("fn f(): void { const n = 4; }", true, false)]
    [InlineData("fn f(a: int[n]): void {}", false, true)]
    [InlineData("fn f(): void { let a: ?int[2][geo.n] = null; }", false, true)]
    public void The_parser_says_what_it_read(string source, bool constants, bool lengths)
    {
        var module = Parse(source);
        Assert.Equal((constants, lengths), (module.MayHoldConstants, module.MayNameLengths));
    }

    [Fact]
    public void Other_declarations_may_hold_anything()
    {
        var module = Parse("fn f(): void {}");
        var other = module with { Declarations = Parse("const n = 4;").Declarations };
        Assert.True(other.MayHoldConstants && other.MayNameLengths);
    }
}
