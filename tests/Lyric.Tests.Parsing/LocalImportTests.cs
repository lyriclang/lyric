using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Xunit;

namespace Lyric.Tests.Parsing;

public class LocalImportTests
{
    private static (Module ast, DiagnosticEngine diag) ParseModule(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        return (new Parser(sm, id, de).ParseModule(), de);
    }

    [Fact]
    public void Block_parses_all_local_import_forms()
    {
        const string source = """
            fn main(): void {
                import std.math;
                import std.fs as fs;
                import std.io { println, print as p };
                import self.helpers { sub { Item, self } };
            }
            """;
        var (ast, de) = ParseModule(source);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var fn = Assert.IsType<FunctionDecl>(Assert.Single(ast.Declarations));
        var stmts = fn.Body!.Statements;
        Assert.Equal(4, stmts.Length);

        var s0 = Assert.IsType<ImportStmt>(stmts[0]);
        Assert.Equal(["std", "math"], s0.Import.Path);
        Assert.Null(s0.Import.Clause);
        Assert.False(s0.Import.IsPublic);

        var s1 = Assert.IsType<ImportStmt>(stmts[1]);
        Assert.Equal("fs", Assert.IsType<ImportAlias>(s1.Import.Clause).Alias);

        var s2 = Assert.IsType<ImportStmt>(stmts[2]);
        var sel2 = Assert.IsType<ImportSelective>(s2.Import.Clause);
        Assert.Equal(["println", "print"], sel2.Names);
        Assert.Equal(["null", "p"], sel2.Renames!.Select(r => r ?? "null").ToArray());

        var s3 = Assert.IsType<ImportStmt>(stmts[3]);
        Assert.Equal(["self", "helpers"], s3.Import.Path);
        var sel3 = Assert.IsType<ImportSelective>(s3.Import.Clause);
        var sub = Assert.IsType<ImportSubgroup>(Assert.Single(sel3.EffectiveItems()));
        Assert.Equal(["sub"], sub.Path);
        Assert.Equal(2, sub.Items.Length);
        Assert.True(((ImportLeaf)sub.Items[1]).IsSelf);

        Assert.Single(AstChildren.Of(s0), s0.Import);
    }

    [Theory]
    [InlineData("pub import std.math;")]
    [InlineData("internal import std.math;")]
    [InlineData("private import std.math;")]
    public void Visibility_word_on_local_import_is_refused(string importLine)
    {
        var source = "fn main(): void {\n    " + importLine + "\n}\n";
        var (_, de) = ParseModule(source);
        Assert.Contains(de.Diagnostics, d => d.Code == "LYR-PAR0053" && d.Severity == Severity.Error);
    }
}
