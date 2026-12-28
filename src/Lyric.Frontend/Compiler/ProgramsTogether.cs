using Lyric.AST;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Compiler;

/// <summary>
/// Whether several programs of one package can be checked as one compilation (spec 14 §1.1,
/// <c>lyric check</c>) and say what they say one by one.
///
/// <para>What an <c>extend</c> block without an interface adds is seen where its module is
/// imported, so a block of one program adds nothing to another's code. A conformance is the whole
/// program's: its methods and its interface are met wherever the block is loaded, imported or
/// not. In one compilation of several programs, a conformance written in a module only one of them
/// loads would be met in the others too, and could take away an error of theirs — unless the
/// block stands beside its type: whoever has a value of the type has loaded it
/// (<see cref="Apart"/>).</para>
///
/// <para>An error of one compilation stands for the programs' only if the programs' modules
/// together could not have made it (<see cref="ApartWithErrors"/>): two names that no program
/// sees at once can still collide where all are in one.</para>
/// </summary>
internal static class ProgramsTogether
{
    /// <summary>What <c>Compilation</c> loads for every program, imported or not.</summary>
    private static readonly string[][] Always =
        [["std", "string"], ["std", "core"], ["std", "iter"], ["std", "fmt"], ["std", "collections"], ["std", "prelude"]];

    /// <summary>Why the programs are checked one by one, or <c>null</c> where one compilation
    /// finds what each of them finds. Asked before anything is checked.</summary>
    public static string? Apart(Compilation compilation, BindingResult binding)
    {
        var reached = compilation.Entries.Select(entry => Reached(compilation, entry)).ToList();
        foreach (var block in compilation.Extensions.Blocks)
        {
            if (block.IsImplicit || block.Decl.Interfaces.Length == 0) continue;
            var home = block.Module;
            if (BesideItsType(block) || reached.All(modules => modules.Contains(home))) continue;
            var interfaces = string.Join(" & ", block.Decl.Interfaces
                .Select(node => Conformance.InterfaceOf(node, binding)?.Name ?? "?"));
            return $"the conformance of '{Named(block)}' to '{interfaces}' in '{home.Name}', which not every program imports";
        }
        return null;
    }

    /// <summary>Why the errors of one compilation may not be the programs', or <c>null</c> where
    /// they are. Asked where <see cref="Apart"/> said nothing and the check found an error.</summary>
    public static string? ApartWithErrors(Compilation compilation)
    {
        var reached = compilation.Entries.Select(entry => Reached(compilation, entry)).ToList();
        var blocks = compilation.Extensions.Blocks.Where(b => !b.IsImplicit).ToList();

        // two functions cannot be one C symbol, in one program
        var exported = new HashSet<string>(StringComparer.Ordinal);
        var interfaceMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in compilation.Modules)
            foreach (var declaration in compilation.AstOf(module).Declarations)
                if (declaration is InterfaceDecl contract)
                    interfaceMembers.UnionWith(contract.Members.Select(m => m.Name));
                else if (declaration is FunctionDecl function
                         && function.Attributes.FirstOrDefault(a => a.Path[^1] == "Export") is { } export
                         && !exported.Add((export.Positional as StringLiteralExpr)?.Value ?? function.Name))
                    return $"two functions are exported as one C symbol, the one in '{module.Name}' among them";

        foreach (var block in blocks)
        {
            if (block.Decl.Interfaces.Length > 0 || BesideItsType(block)) continue;
            var home = block.Module;
            if (reached.All(modules => modules.Contains(home))) continue;
            foreach (var name in NamesOf(block))
                if (interfaceMembers.Contains(name) || block.Target?.Members.LookupLocal(name) is not null
                    || blocks.Any(other => !ReferenceEquals(other, block) && NamesOf(other).Contains(name)))
                    return $"'{name}', which '{home.Name}' adds to '{Named(block)}' and not every program imports, "
                        + "has a second declaration";
        }
        return null;
    }

    private static string Named(ExtensionBlock block) => block.Target?.Name ?? "a type by its shape";

    private static IEnumerable<string> NamesOf(ExtensionBlock block) =>
        block.Methods.Select(m => m.Name).Concat(block.Decl.Statics.Select(s => s.Binding.Name));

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
}
