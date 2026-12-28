using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Compiler;

/// <summary>
/// Whether several programs of one package can be checked as one compilation (spec 14 §1.1,
/// <c>lyric check</c>) and say what they say one by one.
///
/// <para>A conformance is the whole program's: it is met wherever its type and its interface are
/// named, imported or not. In one compilation of several programs, a conformance written in a
/// module only one of them imports would be met in the others too, and could take away an error of
/// theirs. That cannot happen where the block stands beside its type or beside its interfaces — a
/// program that names them imports it — so only a block that stands apart keeps the programs
/// apart. Where one of them asks which interfaces a type has (<c>conformances&lt;T&gt;()</c>), a
/// block beside its interface counts too.</para>
/// </summary>
internal static class ProgramsTogether
{
    /// <summary>What <c>Compilation</c> loads for every program, imported or not.</summary>
    private static readonly string[][] Always =
        [["std", "string"], ["std", "core"], ["std", "iter"], ["std", "fmt"], ["std", "collections"], ["std", "prelude"]];

    /// <summary>Why the programs are checked one by one, or <c>null</c> where one compilation
    /// says the same.</summary>
    public static string? Apart(Compilation compilation, BindingResult binding, bool listedConformances)
    {
        var reached = compilation.Entries.Select(entry => Reached(compilation, entry)).ToList();
        foreach (var block in compilation.Extensions.Blocks)
        {
            if (block.IsImplicit || block.Decl.Interfaces.Length == 0) continue;
            var home = block.Module;
            if (reached.All(modules => modules.Contains(home))) continue;
            if (BesideItsType(block)) continue;
            if (!listedConformances && BesideItsInterfaces(block, binding)) continue;
            var interfaces = string.Join(" & ", block.Decl.Interfaces
                .Select(node => Conformance.InterfaceOf(node, binding)?.Name ?? "?"));
            return $"the conformance of '{block.Target?.Name ?? "a type by its shape"}' to '{interfaces}' in "
                + $"'{home.Name}', which not every program imports";
        }
        return null;
    }

    private static HashSet<ModuleSymbol> Reached(Compilation compilation, ModuleSymbol entry)
    {
        var reached = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<ModuleSymbol>();
        void Take(ModuleSymbol module)
        {
            if (reached.Add(module)) pending.Push(module);
        }
        Take(entry);
        foreach (var path in Always)
            if (compilation.FindModule(path) is { } standard) Take(standard);
        while (pending.Count > 0)
        {
            var module = pending.Pop();
            foreach (var import in Compilation.AllImports(compilation.AstOf(module)))
                foreach (var imported in compilation.ImportedModules(module, import))
                    Take(imported);
        }
        return reached;
    }

    /// <summary>A block on a type its own module declares, at no instance of it: <c>extend
    /// Box&lt;T&gt;</c>, not <c>extend List&lt;Foo&gt;</c>.</summary>
    private static bool BesideItsType(ExtensionBlock block)
    {
        if (block.Target is not { } target || block.Decl.Target is not NamedType written) return false;
        if (!ReferenceEquals(block.Module.Members.LookupLocal(target.Name), target)) return false;
        var parameters = new HashSet<string>(block.Generics.Select(g => g.Name), StringComparer.Ordinal);
        return written.TypeArguments.All(argument =>
            argument is NamedType { Path.Length: 1, TypeArguments.Length: 0 } plain && parameters.Remove(plain.Path[0]));
    }

    /// <summary>A block whose interfaces, and theirs, its own module declares.</summary>
    private static bool BesideItsInterfaces(ExtensionBlock block, BindingResult binding)
    {
        var seen = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
        bool Here(TypeNode node)
        {
            if (Conformance.InterfaceOf(node, binding) is not { } iface) return false;
            if (!ReferenceEquals(block.Module.Members.LookupLocal(iface.Name), iface)) return false;
            return !seen.Add(iface) || iface.Declaration is not InterfaceDecl declared || declared.Interfaces.All(Here);
        }
        return block.Decl.Interfaces.All(Here);
    }
}
