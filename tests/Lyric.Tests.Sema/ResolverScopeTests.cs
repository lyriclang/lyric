using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Tests.Sema;

/// <summary>
/// The phases of the resolver that run for one module can be asked for a set of modules; asked for all of them they give what the whole run gives,
/// asked for none they leave what belongs to a module unresolved.
/// </summary>
public class ResolverScopeTests
{
    private static readonly (string Name, string Text)[] Program =
    [
        ("lib", "pub struct P { pub x: int }\npub fn f(a: int): int { return a; }\n"),
        ("use", "import app.lib { P, f };\npub fn u(): int { let p = P { x = 1 }; return f(p.x); }\n"),
    ];

    private static (Compilation Comp, DiagnosticEngine De, BindingResult Binding) Resolved(Func<Compilation, IReadOnlySet<ModuleSymbol>?> only)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(ScopedCheckTests.RepoRoot(), "stdlib5"), sm, de) };
        foreach (var (name, text) in Program)
        {
            var file = sm.AddVirtual(name + ".lyr", text);
            comp.AddModule(new Parser(sm, file, de).ParseModule(), "app." + name);
        }
        comp.LoadImportedModules(); // the modules of the program are all there when the set is made
        var binding = comp.Resolve(only: only(comp));
        return (comp, de, binding);
    }

    private static string Said(DiagnosticEngine de) => string.Join("\n", de.SortedSnapshot().Select(d => $"{d.Code} {d.Message}"));

    [Fact]
    public void Asked_for_every_module_the_resolver_gives_what_the_whole_run_gives()
    {
        var whole = Resolved(_ => null);
        var all = Resolved(c => c.Modules.ToHashSet());
        Assert.True(whole.Binding.Count > 0);
        Assert.Equal(whole.Binding.Count, all.Binding.Count);
        Assert.Equal(Said(whole.De), Said(all.De));
    }

    [Fact]
    public void Asked_for_no_module_the_resolver_leaves_what_belongs_to_a_module_unresolved()
    {
        var whole = Resolved(_ => null);
        var none = Resolved(_ => new HashSet<ModuleSymbol>());
        Assert.True(none.Binding.Count < whole.Binding.Count, $"{none.Binding.Count} against {whole.Binding.Count}");
    }

    [Fact]
    public void Asked_for_one_module_the_resolver_binds_that_module_and_not_the_other()
    {
        var whole = Resolved(_ => null);
        var lib = Resolved(c => new HashSet<ModuleSymbol> { c.Modules.Single(m => m.FullName == "app.lib") });
        var both = Resolved(c => c.Modules.Where(m => m.FullName.StartsWith("app.")).ToHashSet());
        Assert.True(lib.Binding.Count < both.Binding.Count);
        Assert.True(both.Binding.Count <= whole.Binding.Count);
    }
}
