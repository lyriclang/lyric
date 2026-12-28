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
/// loads is met in the others too, and could take away an error of theirs:</para>
///
/// <para>not where the block stands beside its type — whoever has a value of the type has loaded
/// it. Where it stands beside its interfaces, whoever names one of them has loaded it, and only a
/// method called without that is left (<see cref="Borrowed"/>), or a type asked which interfaces
/// it has. Any other block that not every program loads keeps the programs apart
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

    /// <summary>Why the programs are checked one by one, or <c>null</c> where one compilation may
    /// find what each of them finds. Asked before anything is checked.</summary>
    public static string? Apart(Compilation compilation, BindingResult binding)
    {
        var reached = Reached(compilation);
        foreach (var block in SomePrograms(compilation, reached))
            if (block.Decl.Interfaces.Length > 0 && !BesideItsInterfaces(block, binding))
                return Why(block, binding);
        return null;
    }

    /// <summary>Why what the check found may not be what the programs find, where a conformance
    /// beside its interface is called without it, or <c>null</c>. Asked after the check;
    /// <paramref name="listed"/> where a type was asked for its conformances.</summary>
    public static string? Borrowed(Compilation compilation, BindingResult binding, TypeResult types, bool listed)
    {
        var reached = Reached(compilation);
        var watched = SomePrograms(compilation, reached).Where(b => b.Decl.Interfaces.Length > 0).ToList();
        if (watched.Count == 0) return null;
        if (listed) return Why(watched[0], binding);
        var byName = watched.SelectMany(block => block.Methods.Select(m => (m.Name, block))).ToLookup(x => x.Name, x => x.block, StringComparer.Ordinal);

        var modules = new Dictionary<int, ModuleSymbol>();
        foreach (var module in compilation.Modules) modules[compilation.AstOf(module).Span.File.Value] = module;
        var roots = compilation.Modules.Where(m => !compilation.IsNative(m)).Select(Node (m) => compilation.AstOf(m)).Concat(types.ReparsedRoots);
        var pending = new Stack<Node>(roots);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            foreach (var child in AstChildren.Of(node)) pending.Push(child);
            if (node is not MemberExpr access || !byName.Contains(access.Member)) continue;
            foreach (var block in byName[access.Member])
            {
                if (!MayHave(block, types, access.Target)) continue;
                // every program that holds the call's module holds the block's
                if (modules.TryGetValue(access.Span.File.Value, out var caller)
                    && reached.All(program => !program.Contains(caller) || program.Contains(block.Module))) continue;
                return $"'{access.Member}' of {Why(block, binding)} and is called without it";
            }
        }
        return null;
    }

    /// <summary>Why the errors of one compilation may not be the programs', or <c>null</c> where
    /// they are. Asked where the check found an error.</summary>
    public static string? ApartWithErrors(Compilation compilation)
    {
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

        var blocks = compilation.Extensions.Blocks.Where(b => !b.IsImplicit).ToList();
        foreach (var block in SomePrograms(compilation, Reached(compilation)))
            foreach (var name in NamesOf(block))
                // a conformance's methods are its interface's: only another declaration on the type stands against them
                if (block.Target?.Members.LookupLocal(name) is not null
                    || block.Decl.Interfaces.Length == 0 && interfaceMembers.Contains(name)
                    || blocks.Any(other => !ReferenceEquals(other, block) && MayMeet(block, other) && NamesOf(other).Contains(name)))
                    return $"'{name}', which '{block.Module.Name}' adds to '{Named(block)}' and not every program imports, "
                        + "has a second declaration";
        return null;
    }

    /// <summary>The blocks some program does not load, those beside their type aside: their
    /// values come with them.</summary>
    private static IEnumerable<ExtensionBlock> SomePrograms(Compilation compilation, List<HashSet<ModuleSymbol>> reached) =>
        compilation.Extensions.Blocks.Where(block => !block.IsImplicit && !BesideItsType(block)
            && !reached.All(program => program.Contains(block.Module))).ToList();

    private static string Why(ExtensionBlock block, BindingResult binding)
    {
        var interfaces = string.Join(" & ", block.Decl.Interfaces
            .Select(node => Conformance.InterfaceOf(node, binding)?.Name ?? "?"));
        return $"the conformance of '{Named(block)}' to '{interfaces}' in '{block.Module.Name}', which not every program imports";
    }

    private static string Named(ExtensionBlock block) => block.Target?.Name ?? "a type by its shape";

    private static IEnumerable<string> NamesOf(ExtensionBlock block) =>
        block.Methods.Select(m => m.Name).Concat(block.Decl.Statics.Select(s => s.Binding.Name));

    private static bool MayMeet(ExtensionBlock one, ExtensionBlock other) =>
        one.Target is null || other.Target is null || one.IsBlanketTarget || other.IsBlanketTarget || ReferenceEquals(one.Target, other.Target);

    /// <summary>Whether what stands before the dot may be of the block's target; <c>true</c> where
    /// that is not plain.</summary>
    private static bool MayHave(ExtensionBlock block, TypeResult types, Expr target)
    {
        if (block.Target is not { } wanted || block.IsBlanketTarget) return true;
        var type = types.TypeOf(target);
        while (type is Optional optional) type = optional.Inner;
        // a type parameter's members are its constraints', which name the interface
        if (type is TypeParamType) return false;
        var had = TypeFacts.SymbolOf(type) ?? (type as NonValueType)?.Symbol as TypeSymbol ?? types.RefOf(target) as TypeSymbol;
        if (had is not null) return ReferenceEquals(had, wanted);
        // a built-in type is no class or struct a program declares
        return type is not (PrimitiveType or ArrayOf or TupleOf or FnType) || wanted.Declaration is null;
    }

    private static List<HashSet<ModuleSymbol>> Reached(Compilation compilation) =>
        compilation.Entries.Select(entry => Reached(compilation, entry)).ToList();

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
