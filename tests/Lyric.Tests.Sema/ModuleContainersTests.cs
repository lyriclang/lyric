using System.Reflection;
using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// The result keeps expression types, references and type arguments a container a module. A walk over a whole table
/// goes over the containers in the compilation's module order, and inside one in the order of writing — never in the order
/// of a hash, which diagnostics and the C would otherwise hang on.
/// </summary>
public class ModuleContainersTests
{
    /// <summary>Twelve modules in an order that is neither alphabetic nor the order of their hashes.</summary>
    private static readonly string[] Names = ["zulu", "alpha", "mike", "bravo", "yankee", "delta", "november", "charlie", "echo", "xray", "foxtrot", "kilo"];

    private static (Compilation Comp, SourceManager Sm, DiagnosticEngine De) Modules(Func<string, string> text)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        foreach (var name in Names)
            comp.AddModule(new Parser(sm, sm.AddVirtual(name + ".lyr", text(name)), de).ParseModule(), name);
        return (comp, sm, de);
    }

    [Fact]
    public void A_walk_over_a_table_takes_the_modules_in_order_and_each_in_the_order_of_writing()
    {
        var (comp, _, _) = Modules(_ => "pub fn a(): void { }\npub fn b(): void { }\npub fn c(): void { }\n");
        var result = new TypeResult();
        typeof(TypeResult).GetMethod("UseModules", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(result, [comp]);

        var written = comp.Modules.ToDictionary(m => m, _ => new List<Node>());
        // the third declaration of every module first, from the last module to the first, then the others
        foreach (var index in new[] { 2, 0, 1 })
            foreach (var module in comp.Modules.Reverse())
            {
                var node = comp.AstOf(module).Declarations[index];
                result.BindRef(node, module);
                written[module].Add(node);
            }

        var expected = comp.Modules.SelectMany(m => written[m]).ToArray();
        var walked = result.AllReferences.Select(r => r.Key).ToArray();
        Assert.Equal(expected.Length, walked.Length);
        Assert.All(expected.Zip(walked), pair => Assert.Same(pair.First, pair.Second));
    }

    [Fact]
    public void Diagnostics_of_a_walk_over_the_references_come_in_module_order()
    {
        var (comp, sm, de) = Modules(_ => "inline fn one(): int { return 1; }\npub fn use(): void { let f = one; }\n");
        new TypeChecker(comp, comp.Resolve(), de).Check();
        var files = de.Diagnostics.Where(d => d.Code == "LYR-SEM0183").Select(d => Path.GetFileName(sm.GetPath(d.Span.File))).ToArray();
        Assert.Equal(comp.Modules.Select(m => m.FullName + ".lyr").ToArray(), files);
    }

    [Fact]
    public void The_local_imports_come_in_module_order()
    {
        var (comp, _, de) = Modules(name => name == "zulu"
            ? "pub fn here(): void { }\n"
            : "pub fn use_it(): void { import zulu { here }; here(); }\n");
        var result = new TypeChecker(comp, comp.Resolve(), de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
        var byFile = comp.Modules.ToDictionary(m => comp.AstOf(m).Span.File, m => m.FullName);
        var walked = result.AllLocalImportBindings.Select(b => byFile[b.Declaration!.Span.File]).ToArray();
        Assert.Equal(comp.Modules.Select(m => m.FullName).Where(n => n != "zulu").ToArray(), walked);
    }

    [Fact]
    public void Every_entry_is_in_the_container_of_its_module_and_the_containers_hold_all_of_them()
    {
        var (comp, _, de) = Modules(name => "pub fn value_" + name + "(): int { let x = 1; return x; }\n");
        var result = new TypeChecker(comp, comp.Resolve(), de).Check();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));

        var byFile = comp.Modules.ToDictionary(m => comp.AstOf(m).Span.File, m => m.FullName);
        var containers = ResultContainers.Of(result).ToArray();
        Assert.Equal(comp.Modules.Select(m => m.FullName), containers.Where(c => c.Module.Length > 0).Select(c => c.Module));
        foreach (var (module, entries) in containers)
            Assert.All(entries, entry => Assert.Equal(module, byFile[entry.Node.Span.File]));
        Assert.Equal(result.AllTypes.Count(), containers.Sum(c => c.Entries.Count(e => e.Table == "Types")));
        Assert.Equal(result.AllReferences.Count(), containers.Sum(c => c.Entries.Count(e => e.Table == "Refs")));
    }
}
