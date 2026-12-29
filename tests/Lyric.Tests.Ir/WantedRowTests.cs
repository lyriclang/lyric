using Lyric.Compiler;
using Lyric.Core;
using Lyric.Ir;
using Lyric.Ir.Lowering;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Ir;

/// <summary>
/// A method table, and the methods behind it, come into being where a value of the type is made
/// into an interface value — not for every type that conforms to an interface the program names.
/// </summary>
public class WantedRowTests
{
    private static (IrModule? Ir, DiagnosticEngine Diagnostics) Lower(string source)
    {
        var sm = new SourceManager();
        var id = sm.AddVirtual("test.lyr", source);
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de)
        {
            ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de),
        };
        comp.AddModule(new Parser(sm, id, de).ParseModule());
        var binding = comp.Resolve();
        var types = Semantics.Analyze(comp, binding, de);
        Assert.False(de.HasErrors, string.Join("\n", de.Diagnostics.Select(d => d.Message)));

        return (ModuleLowerer.Lower(comp, binding, types, de, optimize: false), de);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>A table of <c>Deep&lt;int&gt;</c> asks for a method that needs
    /// <c>Deep&lt;Deep&lt;int&gt;&gt;</c>, whose table asks for the next, without end.</summary>
    [Fact]
    public void A_type_that_is_never_made_into_an_interface_value_has_no_table()
    {
        var (ir, de) = Lower("""
            interface Show { fn show(): int; }

            struct Plain :: [Show] { x: int, fn show(): int { return this.x; } }

            struct Deep<T> :: [Show] {
                v: T,
                fn show(): int { return Deep<Deep<T>> { v = this }.show(); }
            }

            fn main(): void {
                let held: Show = Plain { x = 1 };
                let unused = Deep<int> { v = 2 };
                let _ = held.show() + unused.v;
            }
            """);

        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.NotNull(ir);
        Assert.DoesNotContain(ir!.Functions, f => f.Name.Contains("Deep") && f.Name.EndsWith("show", StringComparison.Ordinal));
    }

    /// <summary>A row a later round of the fixed point needs: the value is made into the interface
    /// inside a method that only another table asked for.</summary>
    [Fact]
    public void A_value_made_into_an_interface_by_a_tables_method_gets_its_own_table()
    {
        var (ir, de) = Lower("""
            interface Show { fn show(): int; }

            struct Late :: [Show] { x: int, fn show(): int { return this.x; } }

            struct First :: [Show] {
                x: int,
                fn show(): int { let next: Show = Late { x = this.x }; return next.show(); }
            }

            fn main(): void {
                let held: Show = First { x = 1 };
                let _ = held.show();
            }
            """);

        Assert.DoesNotContain(de.Diagnostics, d => d.Severity == Severity.Error);
        Assert.NotNull(ir);
        Assert.Equal(2, ir!.Impls.Count(row => ir.Types[row.Interface.Value].Name.EndsWith("Show", StringComparison.Ordinal)));
    }
}
