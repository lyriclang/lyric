using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// Module bindings are immutable.
///
/// <para>BOTH SIDES STAND HERE, and that is the purpose of this file: the rule forbids rebinding the
/// NAME rather than mutable global state. A test holding only the prohibition would leave open how far
/// it reaches — and exactly that vagueness let a rule nobody could justify survive twice before.</para>
///
/// <para>The rule stood only as a parenthesised comment in the grammar and as a parser message, without
/// a reason at a place where someone would
/// findet.</para>
/// </summary>
public class GlobalBindingTests
{
    private static DiagnosticEngine Check(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    private static void Allowed(string source)
    {
        var de = Check(source);
        Assert.False(de.HasErrors,
            string.Join(" | ", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    /// <summary>A module-level 'var' is written from any function (design/v5/spec/07 V5 G5);
    /// a module-level 'let' and a 'static let' are not.</summary>
    [Fact]
    public void A_module_level_var_is_written() =>
        Allowed("var n = 0;\nfn bump(): void { n += 1; }\nfn main(): int { n = 5; bump(); return n; }");

    [Fact]
    public void A_module_level_let_is_not_written()
    {
        var d = Assert.Single(Check("let n = 0;\nfn main(): int { n = 5; return n; }").Diagnostics, x => x.Code == "LYR-SEM0019");
        Assert.Contains("module-level 'let'", d.Message);
    }

    [Fact]
    public void A_module_level_let_is_fine() =>
        Allowed("let n = 0;\nfn main(): int { return n; }");

    [Fact]
    public void The_content_of_a_global_array_stays_mutable() =>
        // A 'let' binds the name rather than the content. Without this test the rule would read as a
        // prohibition of global state, and it is not that.
        Allowed("""
            let zahlen = [1, 2, 3];
            fn main(): int { zahlen[0] = 99; return zahlen[0]; }
            """);

    [Fact]
    public void The_fields_of_a_global_object_stay_mutable() =>
        Allowed("""
            class Zaehler { var stand: int = 0, }
            let z = Zaehler { };
            fn main(): int { z.stand = 42; return z.stand; }
            """);

    private static DiagnosticEngine CheckModules(params (string File, string ModuleName, string Source)[] modules)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        foreach (var (file, moduleName, source) in modules)
        {
            var id = sm.AddVirtual(file, source);
            var ast = new Parser(sm, id, de).ParseModule();
            if (moduleName == "main") comp.AddModule(ast);
            else comp.AddModule(ast, moduleName);
        }
        Semantics.Analyze(comp, comp.Resolve(), de);
        return de;
    }

    [Fact]
    public void A_qualified_module_var_supports_assign_compound_increment_and_place()
    {
        var de = CheckModules(
            ("counter.lyr", "counter", """
                pub var count: int = 1;
                """),
            ("main.lyr", "main", """
                import counter;

                fn bump(&v: int): void {
                    v += 10;
                }

                fn main(): int {
                    counter.count = 5;
                    counter.count += 2;
                    counter.count++;
                    bump(&counter.count);
                    return counter.count;
                }
                """));
        Assert.False(de.HasErrors, string.Join(" | ", de.Diagnostics));
    }

    [Fact]
    public void A_qualified_module_let_rejects_write_with_immutable_note()
    {
        var de = CheckModules(
            ("counter.lyr", "counter", """
                pub let fixedValue: int = 7;
                """),
            ("main.lyr", "main", """
                import counter;

                fn main(): int {
                    counter.fixedValue = 9;
                    return counter.fixedValue;
                }
                """));
        var d = Assert.Single(de.Diagnostics, x => x.Code == "LYR-SEM0019");
        Assert.Contains("module-level 'let'", d.Message);
        Assert.Contains(d.Notes ?? [], n => n.Message == "declared immutable here");
    }

    [Fact]
    public void The_name_itself_cannot_be_rebound() =>
        // The only thing the rule really prevents.
        Assert.Contains(Check("""
            let n = 0;
            fn main(): int { n = 5; return n; }
            """).Diagnostics, d => d.Code == "LYR-SEM0019");
}
