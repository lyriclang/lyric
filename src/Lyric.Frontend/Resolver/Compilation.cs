using Lyric.AST;
using Lyric.Core;

namespace Lyric.Resolver;

/// <summary>
/// What a <see cref="Compilation.ModuleLoader"/> produces for one module path.
///
/// <para>A named record rather than a tuple: the third member is documentation and the second is a
/// flag, and at that width a positional tuple stops being readable at the call site. Declared here,
/// where the consumer is, so the loader's implementation can live beside the parser without the
/// resolver depending on it.</para>
/// </summary>
public sealed record LoadedModule(Module Ast, bool IsNative, DocumentationTable Documentation);

/// <summary>
/// Holds the parsed modules of a translation unit and drives resolution.
///
/// Single-file first: usually one module, but several are possible, and then their imports resolve
/// against each other. Modules outside the compilation (the standard library) count as
/// extern/opak.
/// </summary>
public sealed class Compilation
{
    private readonly SourceManager _sm;
    private readonly DiagnosticEngine _de;
    private readonly SymbolTable _builtins = BuiltinTypes.CreateScope();
    private readonly List<ModuleSymbol> _modules = new();
    private readonly Dictionary<ModuleSymbol, Module> _asts = new(ReferenceEqualityComparer.Instance);

    /// <summary>Each module's tree as it was loaded, before the resolver's synthesis took the
    /// synthesized interfaces off its type declarations: what a rebuild after a macro
    /// round starts from, so that the round's resolver synthesizes them again; written into the
    /// shared parse, the stripped declarations would leave the second resolver nothing to
    /// synthesize.</summary>
    private readonly Dictionary<ModuleSymbol, Module> _loaded = new(ReferenceEqualityComparer.Instance);

    /// <summary>What each module's check depends on (the modules its names reach, over and over), as an edit taken in place leaves it: kept from one edit to
    /// the next and made again for the modules the edit checked, and for those whose list holds one of them. Null until an edit first wants it.</summary>
    internal Dictionary<string, IReadOnlyCollection<string>>? DependencyTable { get; set; }

    public Compilation(SourceManager sm, DiagnosticEngine de, SymbolTable? builtins = null)
    {
        _sm = sm;
        _de = de;
        _builtins = builtins ?? BuiltinTypes.CreateScope();
    }

    private readonly HashSet<ModuleSymbol> _native = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ModuleSymbol> _cached = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<ModuleSymbol> Modules => _modules;
    public int CachedExtensionCount { get; private set; }

    public bool IsCached(ModuleSymbol module) => _cached.Contains(module);

    /// <summary>Set where every cached module was attached with all it imports (a query that starts
    /// from a package's last check): their imports are not looked for again, which would ask the
    /// loader — and so the disk — about every name they import, found or not, on each query.</summary>
    public bool SkipCachedImports { get; set; }

    /// <summary>What a cached module imports, where it is known without resolving its imports again:
    /// the order of initialization walks every module's imports, and for the two hundred modules a
    /// package seed attaches that is most of what a query does before it checks anything.</summary>
    public Func<ModuleSymbol, IReadOnlyList<ModuleSymbol>?>? CachedImportsOf { get; set; }

    internal void AttachCached(
        IReadOnlyList<ModuleSymbol> modules,
        IReadOnlyDictionary<ModuleSymbol, Module> asts,
        IReadOnlyDictionary<ModuleSymbol, Module> loadedAsts,
        IReadOnlySet<ModuleSymbol> native,
        DocumentationTable documentation,
        IReadOnlyList<ExtensionBlock> extensions)
    {
        foreach (var module in modules)
        {
            _modules.Add(module);
            _asts[module] = asts[module];
            _loaded[module] = loadedAsts[module];
            if (native.Contains(module)) _native.Add(module);
            _cached.Add(module);
        }
        Documentation.Absorb(documentation);
        foreach (var block in extensions) Extensions.Add(block);
        CachedExtensionCount = Extensions.Blocks.Count;
        Extensions.BuildIndex();
    }

    internal void PreloadModules(IEnumerable<string[]> modulePaths)
    {
        if (ModuleLoader is null) return;
        foreach (var path in modulePaths)
        {
            if (FindModule(path) is not null) continue;
            if (ModuleLoader(path) is { } loaded)
                AddModule(loaded.Ast, string.Join('.', path), loaded.IsNative, loaded.Documentation);
        }
    }
    public SymbolTable Builtins => _builtins;

    /// <summary>The source text a span covers: what <c>@callerExpr</c> hands a call's callee.</summary>
    public string TextOf(Span span) => _sm.Slice(span).ToString();

    /// <summary>The sources, for a part of a file parsed again.</summary>
    public SourceManager Sources => _sm;
    public ExtensionRegistry Extensions { get; } = new();


    /// <summary>
    /// Loads a module that is not yet in the compilation. Returns <c>null</c> when the path does
    /// not exist.
    ///
    /// <para>A delegate rather than a fixed dependency, so <c>Lyric.Resolver</c> need not
    /// reference <c>Lyric.Parsing</c>. The implementation lives where the parser lives.</para>
    /// </summary>
    public Func<string[], LoadedModule?>? ModuleLoader { get; set; }

    /// <summary>
    /// The file of a package's ROOT MODULE, without its ending:
    /// <c>src/lib.lyr</c> is the module of the package's own name —
    /// <c>import geo { Circle }</c> —, the one exception to "a module is named by its path".
    /// There is no module <c>geo.lib</c> beside it; a directory <c>src/lib/</c> is a namespace
    /// like any other.
    /// </summary>
    public const string RootModuleFile = "lib";

    /// <summary>
    /// Whether a package of the program holds a module of this path — as a FILE, loaded or not.
    /// <c>null</c> where modules are not files of packages (a host's modules).
    ///
    /// <para>For the one-namespace check: asked only of what a program loaded, the
    /// answer depended on the importer — a library declaring <c>shapes</c> beside its module
    /// <c>geo.shapes</c> was refused in the program that imported both, and accepted in the
    /// next.</para>
    /// </summary>
    public Func<string[], bool>? ModuleOnDisk { get; set; }

    /// <summary>Whether the analysis reports what it finds about style and about use. A check of one
    /// rule says no, so that a function nothing calls does not answer in its place.</summary>
    public bool Lints { get; init; } = true;

    /// <summary>Whether the program is a library C links: <see cref="Entry"/> is its root module,
    /// which has no <c>main</c>; the exports are what it starts from.</summary>
    public bool Library { get; init; }

    /// <summary>What each package of the program declares it imports from: a module imports
    /// from its own package, from <c>std</c>, and from these alone. <c>null</c> where no package
    /// rules apply.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>>? PackageDependencies { get; init; }

    /// <summary>The edition of each package of the program, by its name; <c>null</c> where no
    /// package map was provided.</summary>
    public IReadOnlyDictionary<string, string>? PackageEditions { get; init; }

    /// <summary>Whether the borrow rules take a parameter they would have 'keep' for one that has
    /// it, and say what follows for its callers in the same run: <c>lyric fix --edition</c>.</summary>
    public bool FollowKeeps { get; init; }

    /// <summary>The edition <paramref name="module"/> is read in: its package's, the toolchain's
    /// for <c>std</c>, <see cref="Editions.Default"/> for a file outside every package.</summary>
    /// <summary>Whether what this file writes is held to the signatures the borrow rules read —
    /// 'keep', and a view without 'mut' only reads: a package of edition 5.4, and std, whose
    /// signatures those packages rely on.</summary>
    public bool HoldsBorrowsIn(FileId file)
    {
        if (_heldFiles is null || _heldFilesOver != Modules.Count)
        {
            _heldFilesOver = Modules.Count;
            _heldFiles = [];
            foreach (var module in Modules)
                if (module.Path[0] == "std" || EditionOf(module) != Editions.Five)
                    _heldFiles.Add(AstOf(module).Span.File);
        }
        return _heldFiles.Contains(file);
    }

    private HashSet<FileId>? _heldFiles;
    private int _heldFilesOver;

    public string EditionOf(ModuleSymbol module) =>
        module.Path[0] == "std" ? Editions.Std
        : PackageEditions is { } editions && editions.TryGetValue(module.Path[0], out var edition) ? edition
        : Editions.Default;

    /// <summary>The package roots known to this compilation; <c>null</c> when no package map was
    /// provided (standalone/test compilations).</summary>
    public IReadOnlySet<string>? KnownPackages { get; init; }

    /// <summary>Whether <paramref name="from"/> belongs to a package whose root can be named via
    /// a leading <c>self</c> segment in an import path.</summary>
    public bool HasPackageRoot(ModuleSymbol from)
    {
        if (from.Path.Length == 0) return false;
        if (KnownPackages is not null)
            return KnownPackages.Contains(from.Path[0]) || from.Path[0] == "std";
        return from.Path.Length > 1 || _modules.Any(m => m.Path.Length > 1 && m.Path[0] == from.Path[0]);
    }

    /// <summary>Expands a leading <c>self</c> segment in <paramref name="path"/> to
    /// <paramref name="from"/>'s package root segment; returns <c>false</c> when <c>self</c>
    /// appears without a package root.</summary>
    public bool TryResolveImportPath(ModuleSymbol from, string[] path, out string[] resolved)
    {
        if (path.Length == 0) { resolved = path; return false; }
        if (path[0] != "self") { resolved = path; return true; }
        if (!HasPackageRoot(from)) { resolved = path; return false; }
        resolved = [from.Path[0], .. path[1..]];
        return true;
    }

    private static string[] ConcatPath(string[] left, string[] right)
    {
        var combined = new string[left.Length + right.Length];
        left.CopyTo(combined, 0);
        right.CopyTo(combined, left.Length);
        return combined;
    }

    /// <summary>Every module path an import could refer to, for preloading before resolution.</summary>
    private IEnumerable<string[]> CandidateModulePaths(ModuleSymbol from, ImportDecl import)
    {
        if (!TryResolveImportPath(from, import.Path, out var basePath)) yield break;
        yield return basePath;
        if (import.Clause is not ImportSelective sel) yield break;

        foreach (var candidate in Walk(basePath, sel.EffectiveItems()))
            yield return candidate;

        static IEnumerable<string[]> Walk(string[] prefix, IReadOnlyList<ImportNode> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                    {
                        var subPath = ConcatPath(prefix, sub.Path);
                        yield return subPath;
                        foreach (var inner in Walk(subPath, sub.Items))
                            yield return inner;
                        break;
                    }
                    case ImportLeaf leaf when !leaf.IsSelf:
                    {
                        if (leaf.Path.Length > 1)
                            yield return ConcatPath(prefix, leaf.Path[..^1]);
                        yield return ConcatPath(prefix, leaf.Path);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Every distinct loaded module that <paramref name="import"/> brings in from
    /// <paramref name="from"/>, handling <c>self.</c> prefixes and grouped import trees.</summary>
    public IEnumerable<ModuleSymbol> ImportedModules(ModuleSymbol from, ImportDecl import)
    {
        if (!TryResolveImportPath(from, import.Path, out var basePath)) yield break;
        if (import.Clause is not ImportSelective sel)
        {
            if (FindModule(basePath) is { } target) yield return target;
            yield break;
        }

        var seen = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var mod in Walk(basePath, sel.EffectiveItems()))
            if (seen.Add(mod))
                yield return mod;

        IEnumerable<ModuleSymbol> Walk(string[] prefix, IReadOnlyList<ImportNode> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                        foreach (var mod in Walk(ConcatPath(prefix, sub.Path), sub.Items))
                            yield return mod;
                        break;
                    case ImportLeaf leaf when leaf.IsSelf:
                        if (FindModule(prefix) is { } selfMod) yield return selfMod;
                        break;
                    case ImportLeaf leaf:
                    {
                        var parentPath = leaf.Path.Length == 1 ? prefix : ConcatPath(prefix, leaf.Path[..^1]);
                        var subPath = ConcatPath(parentPath, [leaf.Path[^1]]);
                        var parentMod = FindModule(parentPath);
                        var subMod = FindModule(subPath);
                        var found = parentMod?.Members.LookupLocal(leaf.Path[^1]);
                        if (subMod is not null && (found is null || (found is ImportBindingSymbol { Target: ModuleSymbol m } && m.Path.SequenceEqual(subPath))))
                            yield return subMod;
                        else if (parentMod is not null)
                            yield return parentMod;
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="symbol"/> may be named from <paramref name="from"/>: a
    /// <c>pub</c> declaration everywhere, an <c>internal</c> one in its own package, a
    /// <c>private</c> one in its own module, and an import only in the module that wrote it.
    /// THE check of every route a name takes out of its module — import, qualified path, type,
    /// initializer, pattern — so a route cannot forget it.
    /// </summary>
    public bool Visible(Symbol symbol, ModuleSymbol from)
    {
        if (symbol.Home is not { } home || ReferenceEquals(home, from)) return true;
        if (symbol is ImportBindingSymbol { Reexported: true }) return true; // passed on
        if (symbol is ImportBindingSymbol or ExternalSymbol) return false;
        return VisibilityOf(symbol) switch
        {
            Visibility.Public => true,
            Visibility.Internal => PackageOf(home) == PackageOf(from),
            _ => false,
        };
    }

    /// <summary>Whether <paramref name="symbol"/> may be passed on by a <c>pub import</c>:
    /// a module, a <c>pub</c> declaration, or what another <c>pub import</c> passed on.</summary>
    public bool Exported(Symbol symbol) => symbol switch
    {
        ModuleSymbol => true,
        ImportBindingSymbol binding => binding.Reexported,
        ExternalSymbol => true, // unresolved: reported where it is not found
        _ => symbol.Home is null || VisibilityOf(symbol) == Visibility.Public,
    };

    /// <summary>Whether <paramref name="file"/> is text the compiler wrote — a synthesized
    /// conformance — rather than a program's own.</summary>
    public bool IsSynthesized(FileId file) => _sm.OriginOf(file) is not null;

    /// <summary>The prelude: <c>std.prelude</c>, whose names every
    /// module of a program names without an import; <c>null</c> without a standard library.</summary>
    public ModuleSymbol? Prelude => FindModule(["std", "prelude"]);

    /// <summary>What the prelude passes on under <paramref name="name"/> — what it stands for, not
    /// the binding; <c>null</c> where the prelude has no such name.</summary>
    public Symbol? PreludeMember(string name)
    {
        var found = Prelude?.Members.LookupLocal(name);
        while (found is ImportBindingSymbol binding) found = binding.Target;
        return found;
    }

    /// <summary>The functions the prelude passes on under <paramref name="name"/>.</summary>
    public IReadOnlyList<FunctionSymbol> PreludeOverloads(string name) =>
        Prelude?.Members.OverloadsLocal(name) ?? [];

    /// <summary>Why <paramref name="symbol"/> is not visible elsewhere, for the diagnostic.</summary>
    public string Hidden(Symbol symbol) =>
        symbol is ImportBindingSymbol or ExternalSymbol
            ? $"'{symbol.Name}' is an import of module '{symbol.Home?.FullName}', and an import is its module's own"
            : VisibilityOf(symbol) == Visibility.Internal
                ? $"'{symbol.Name}' is internal to package '{(symbol.Home is { } home ? PackageOf(home) : "?")}'"
                : $"'{symbol.Name}' is private to module '{symbol.Home?.FullName}'";

    /// <summary>Secondary label pointing to the inaccessible declaration's header/visibility span.</summary>
    public static LabeledSpan? HiddenLabel(Symbol symbol)
    {
        if (symbol.Declaration is not { } decl) return null;
        var span = decl switch
        {
            INamedDecl n when n.NameSpan.File.IsValid => n.NameSpan,
            GlobalBindingDecl g when g.Binding.NameSpan.File.IsValid => g.Binding.NameSpan,
            StaticBindingDecl sb when sb.Binding.NameSpan.File.IsValid => sb.Binding.NameSpan,
            _ => decl.Span,
        };
        if (!span.File.IsValid) return null;
        var label = symbol is ImportBindingSymbol or ExternalSymbol
            ? "inaccessible here"
            : decl is FunctionDecl { IsPrivateHelper: true } || VisibilityOf(symbol) == Visibility.Private
                ? "declared private here"
                : "inaccessible here";
        return new LabeledSpan(span, label);
    }

    /// <summary>A package is named by the first segment of its modules' paths; a single
    /// file is a package of its own, <c>std</c> is one.</summary>
    public static string PackageOf(ModuleSymbol module) => module.Path.Length > 0 ? module.Path[0] : "";

    private static Visibility VisibilityOf(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Visibility,
        FunctionSymbol f => f.Visibility,
        GlobalSymbol g => g.Visibility,
        FieldSymbol f => f.Visibility,
        _ => Visibility.Public, // a variant is as visible as its enum, which the route named
    };

    /// <summary>
    /// The module the program starts in: its <c>main</c> is the program's root,
    /// and a <c>main</c> anywhere else is an ordinary function. <c>null</c> for a workspace,
    /// which holds several programs side by side.
    /// </summary>
    public ModuleSymbol? Entry { get; set; }

    /// <summary>The entry modules of a compilation of several programs (<c>lyric check</c>);
    /// empty otherwise.</summary>
    public IReadOnlyList<ModuleSymbol> Entries { get; set; } = [];

    /// <summary>Whether <paramref name="module"/> is where a program of this compilation
    /// starts.</summary>
    public bool IsEntry(ModuleSymbol module) =>
        Entries.Count > 0 ? Entries.Contains(module) : ReferenceEquals(Entry, module);

    /// <summary>
    /// The documentation of every module in this compilation, gathered as they are added.
    ///
    /// <para>Here rather than beside the syntax because a doc block is written per file and asked
    /// for per program: hovering a standard library call has to reach a table the entry module knows
    /// nothing about.</para>
    /// </summary>
    public DocumentationTable Documentation { get; } = new();

    /// <summary>What the links of the documentation name, once the checker has run: the lint that
    /// reports the broken ones and <c>lyric doc</c>, which links the others, read the same.</summary>
    public Sema.DocLinks? DocLinks { get; set; }

    /// <summary>
    /// Does the module come from the standard library? Only there is a bodyless function an import
    /// declaration; anywhere else it is an error (<c>LYR-SEM0051</c>).
    ///
    /// <para>The property follows the ORIGIN, not the content.
    /// a user could obtain native functions by naming their module <c>std.foo</c>.</para>
    /// </summary>
    public bool IsNative(ModuleSymbol module) => _native.Contains(module);

    /// <summary>Whether the warning passes look at <c>std</c>'s modules too — a build that says the
    /// other packages' warnings (<c>--warn-deps</c>). Off, what <c>std</c> says of itself is not looked for.</summary>
    public bool WarnNative { get; init; }

    /// <summary>Whether the warning passes skip <paramref name="module"/>: one of <c>std</c>'s, unless
    /// they look there too.</summary>
    public bool Unwatched(ModuleSymbol module) => IsNative(module) && !WarnNative;

    private HashSet<ModuleSymbol>? _preludeSources;

    /// <summary>The modules the prelude passes names on from, once.</summary>
    private HashSet<ModuleSymbol> PreludeSources()
    {
        if (_preludeSources is { } known) return known;
        var found = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);
        if (Prelude is { } prelude)
            foreach (var decl in AstOf(prelude).Declarations)
                if (decl is ImportDecl imp)
                    foreach (var source in ImportedModules(prelude, imp))
                        found.Add(source);
        return _preludeSources = found;
    }

    /// <summary>
    /// Whether a block reaches the code of <paramref name="from"/> (spec 04 rule
    /// 10): a conformance block — <c>extend T :: [I] { … }</c>, the
    /// synthesized ones among them — wherever its type is, its module imported or not, since the
    /// conformance is the program's (05 §13 rule 4: one per type and interface in the whole
    /// program); a block of methods alone where its module is seen (04 rule 9). Before W7 every
    /// block asked <see cref="Sees"/>, and a type reached through a re-export, a return value or
    /// a field came without the conformances its own module gave it.
    /// </summary>
    /// <summary>Every <see cref="ImportDecl"/> in <paramref name="root"/> in source order,
    /// including top-level declarations and block-scoped <see cref="ImportStmt"/>s.</summary>
    public static IEnumerable<ImportDecl> AllImports(Node root)
    {
        // a module's tree is not changed once made (an edit gives another tree), and the walk over every module of a program is what a check of
        // the importers of an edited module cost most of
        if (root is Module whole) return TreeImports.Of.GetValue(whole, tree => AllImportsOf(tree).ToArray());
        return AllImportsOf(root);
    }

    private static List<ImportDecl> AllImportsOf(Node root)
    {
        var list = new List<ImportDecl>();
        var stack = new Stack<Node>();
        var children = new List<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is ImportDecl imp)
            {
                list.Add(imp);
                continue;
            }
            children.Clear();
            foreach (var child in AstChildren.Of(node))
                children.Add(child);
            for (var i = children.Count - 1; i >= 0; i--)
                stack.Push(children[i]);
        }
        return list;
    }

    public bool Reaches(ModuleSymbol? from, ExtensionBlock block, IReadOnlyList<ModuleSymbol>? localImports = null) =>
        block.Decl.Interfaces.Length > 0 || from is null || Sees(from, block.Module, without: null, localImports);

    /// <summary>Whether a block's method reaches the code of <paramref name="from"/>: with its
    /// block (<see cref="Reaches(ModuleSymbol?, ExtensionBlock, IReadOnlyList{ModuleSymbol}?)"/>).</summary>
    public bool Reaches(ModuleSymbol? from, ExtensionMethod method, IReadOnlyList<ModuleSymbol>? localImports = null) =>
        method.InConformanceBlock || from is null || Sees(from, method.Module, without: null, localImports);

    /// <summary>Does module <paramref name="from"/> see declarations from <paramref name="to"/>?
    /// The same module, or an import of <paramref name="to"/> other than those in
    /// <paramref name="without"/> — the answer the module would get with them taken out.</summary>
    public bool Sees(ModuleSymbol from, ModuleSymbol to, IReadOnlySet<ImportDecl>? without = null,
        IReadOnlyList<ModuleSymbol>? localImports = null)
    {
        if (ReferenceEquals(from, to)) return true;

        // 'std.core' is always visible without an import. It is the module the language itself
        // uses: 'panic' and 'coroutineEnded' live there and are bound by the compiler, in a
        // dispatcher nobody wrote.
        //
        // The 'Display' extensions for the built-ins hang there too, so without this rule a
        // program would have to import 'std.core' just to satisfy the constraint of
        // does. The same model as Roslyn's well-known members.
        if (to.FullName == "std.core") return true;
        // The prelude stands in every module (04 §4 rule 4): a module it takes names from is seen as
        // std.core is, so a block on a collection the prelude names reaches whoever names it.
        if (PreludeSources().Contains(to)) return true;
        foreach (var decl in AstOf(from).Declarations)
            if (decl is ImportDecl imp && without?.Contains(imp) != true)
                foreach (var t in ImportedModules(from, imp))
                    if (Brings(t, to))
                        return true;
        if (localImports is not null)
            foreach (var local in localImports)
                if (Brings(local, to))
                    return true;
        return false;
    }

    /// <summary>Whether an import of <paramref name="imported"/> brings the blocks of
    /// <paramref name="to"/> into sight.</summary>
    public bool Brings(ModuleSymbol imported, ModuleSymbol to) =>
        PassesOn(imported, to, new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance));

    /// <summary>Whether importing <paramref name="imported"/> brings <paramref name="to"/>'s extensions
    /// along: it is the module, or it passes it on with a <c>pub import</c> — a chain of them, as a
    /// name travels. <paramref name="walked"/> ends a cycle of re-exports.</summary>
    private bool PassesOn(ModuleSymbol imported, ModuleSymbol to, HashSet<ModuleSymbol> walked)
    {
        if (ReferenceEquals(imported, to)) return true;
        if (!walked.Add(imported)) return false;
        foreach (var decl in AstOf(imported).Declarations)
            if (decl is ImportDecl { IsPublic: true } passed)
                foreach (var next in ImportedModules(imported, passed))
                    if (PassesOn(next, to, walked))
                        return true;
        return false;
    }

    /// <summary>
    /// Registers a module. A <paramref name="name"/> given by the caller wins; otherwise the header
    /// decides, and without one the module is "main".
    ///
    /// <para>The caller wins because it knows something the file does not: a loaded module was found
    /// at a path, and a host that supplies a name needs that name to call back in. When the header
    /// disagrees with a path it was loaded from, the mismatch is reported before this is
    /// reached — here the name is simply the authority.</para>
    /// </summary>
    /// <param name="documentation">What was written above the declarations of this module.
    /// <c>null</c> means none was kept — a caller that parsed without holding on to it, and a
    /// program that then has no documentation to show rather than the wrong one.</param>
    public ModuleSymbol AddModule(Module ast, string? name = null, bool isNative = false,
        DocumentationTable? documentation = null)
    {
        // a header that names nothing is Lyric 5's: where the module's attributes stand
        if (ast.Header is { Segments.Length: > 0 } header)
            _de.Report("LYR-RES0008", Severity.Error, header.Span,
                "a module is named by its path: the 'module' header is gone");

        var path = name is not null ? name.Split('.')
                 : ["main"];

        // Two files claiming one module name: everything downstream assumes a name means ONE
        // module — imports find the first, symbols of the second shadow nothing and resolve
        // nowhere obvious. The import loaders guard with FindModule before loading, so this fires
        // for two ROOTS of a project compilation, which is exactly where a user can cause it.
        if (FindModule(path) is { } existing)
        {
            var second = ast.Header?.Span ?? ast.Span;
            var firstAst = AstOf(existing);
            _de.Report("LYR-RES0007", Severity.Error, second,
                $"module '{string.Join('.', path)}' is declared by more than one file",
                new DiagnosticNote(firstAst.Header?.Span ?? firstAst.Span, "also declared here"));
        }

        var members = new SymbolTable(_builtins); // the parent is the builtins, so 'int' and friends resolve through the lookup chain
        var symbol = new ModuleSymbol(path, members, ast);
        _modules.Add(symbol);
        _asts[symbol] = ast;
        _loaded[symbol] = ast;
        if (isNative) _native.Add(symbol);
        if (documentation is not null) Documentation.Absorb(documentation);
        return symbol;
    }

    /// <summary>
    /// Modules the COMPILER itself needs, regardless of what the user imports: the f-string
    /// lowering calls <c>std.string.concat</c> and the <c>fromXxx</c> converters.
    /// </summary>
    private static readonly string[][] WellKnownModules =
        [["std", "string"], ["std", "core"], ["std", "iter"], ["std", "fmt"],
            ["std", "collections"], ["std", "prelude"]];

    /// <summary>
    /// The home of <c>Cancelled</c>, what a coroutine's yield throws when
    /// <c>close()</c> unwinds it: a program with a coroutine needs it whether or not it
    /// imports the module. Loaded only then — it is the scheduler's home and grows with it.
    /// </summary>
    private static readonly string[] CancelledHome = ["std", "task"];

    /// <summary>The home of the raw pointer types, what <c>*T</c> and <c>*mut T</c> stand
    /// for.</summary>
    private static readonly string[] PointerHome = ["std", "ffi"];

    /// <summary>
    /// Loads everything an <c>import</c> requires and that is not there yet, transitively.
    ///
    /// <para>It runs BEFORE resolution rather than during it, or the module list would grow while
    /// the resolver iterates over it. The loop is index-based because <c>_modules</c> grows in its
    /// body.</para>
    ///
    /// <para>A cycle terminates by itself: only what <see cref="FindModule"/> does not yet know is
    /// loaded, and registration happens before a module's own imports are examined.</para>
    /// </summary>
    public void LoadImportedModules()
    {
        if (ModuleLoader is null) return;

        foreach (var path in WellKnownModules)
        {
            if (FindModule(path) is not null) continue;
            if (ModuleLoader(path) is not { } wellKnown) continue; // without a stdlib path this does not apply
            AddModule(wellKnown.Ast, string.Join('.', path), wellKnown.IsNative,
                wellKnown.Documentation);
        }

        LoadImports(0);

        // '*T' names the library's pointer types without an import: loaded where one is written,
        // and only there, since a module of the library costs every program that has it.
        if (FindModule(PointerHome) is null && _modules.Any(m => AstOf(m).NamesPointers)
            && ModuleLoader(PointerHome) is { } ffi)
        {
            var from = _modules.Count;
            AddModule(ffi.Ast, string.Join('.', PointerHome), ffi.IsNative, ffi.Documentation);
            LoadImports(from);
        }

        if (FindModule(CancelledHome) is null && _modules.Any(m => !IsCached(m) && UsesCoroutines(AstOf(m)))
            && ModuleLoader(CancelledHome) is { } task)
        {
            var from = _modules.Count;
            AddModule(task.Ast, string.Join('.', CancelledHome), task.IsNative, task.Documentation);
            LoadImports(from);
        }
    }

    /// <summary>Whether a module holds a coroutine: a yield, or a generator that yields nowhere —
    /// a body that returns no value, or only throws. Without the check, such a generator would
    /// find no std.task, and its <c>using</c> and its <c>close()</c> would be refused. A function
    /// that only returns one, as <c>std.core</c>'s <c>sequence</c> does, makes none.</summary>
    private static bool UsesCoroutines(Module ast)
    {
        var pending = new Stack<Node>();
        pending.Push(ast);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node is YieldStmt || node is FunctionDecl fn && CoroutineShape.IsCoroutine(fn)) return true;
            foreach (var child in AstChildren.Of(node)) pending.Push(child);
        }
        return false;
    }

    /// <summary>The names the loader was asked for while the imports were followed, in this
    /// compilation only: a rebuild after a macro's expansion is a new compilation and asks again.</summary>
    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);

    /// <summary>What the modules from <paramref name="from"/> on import, transitively.</summary>
    private void LoadImports(int from)
    {
        for (var i = from; i < _modules.Count; i++)
        {
            var importer = _modules[i];
            if (SkipCachedImports && IsCached(importer)) continue;
            foreach (var import in AllImports(AstOf(importer)))
            {
                foreach (var path in CandidateModulePaths(importer, import))
                {
                    if (FindModule(path) is not null) continue;
                    var name = string.Join('.', path);
                    // The loader's answer is a function of the name alone, and an import of one item
                    // asks for it as a module first: the same few hundred names come up from every
                    // module that imports them, nearly all of them files that do not exist, each
                    // one a disk lookup. Asked once; a module that was found is in the table above.
                    if (!_asked.Add(name)) continue;
                    if (ModuleLoader(path) is not { } loaded) continue;

                    AddModule(loaded.Ast, name, loaded.IsNative, loaded.Documentation);
                }
            }
        }
    }

    public Module AstOf(ModuleSymbol module) => _asts[module];

    /// <summary>The module's tree as it was loaded (see <c>_loaded</c>).</summary>
    public Module LoadedAstOf(ModuleSymbol module) => _loaded[module];

    /// <summary>The resolver's view of the module's tree, with what the synthesis took off its
    /// declarations: this compilation's alone, the loaded tree stays as it was.</summary>
    public void ReplaceAst(ModuleSymbol module, Module ast) => _asts[module] = ast;

    /// <summary>
    /// Gives a module the tree of an edit that changed no declaration — only what functions do — and leaves every symbol where it was:
    /// each symbol, block and binding that stood for a node of the old tree stands for the node of the new tree that is in its place. Nothing
    /// outside the module needs to know. Returns <c>null</c> when it was done, and otherwise why it cannot be (nothing is touched then):
    /// the module is cached; the resolver rewrote its tree or wrote blocks for it (a conformance it implies); the declarations differ
    /// (<see cref="Sema.NodeText.Skeleton"/>); the trees are not alike node for node.
    /// </summary>
    /// <param name="parsed">The module read from the new text, with the file id the module has (<see cref="SourceManager.Update"/>).</param>
    public string? TryReplaceBodies(ModuleSymbol module, Module parsed, BindingResult binding, Sema.TypeResult types, DocumentationTable? documentation = null)
    {
        if (IsCached(module)) return "the module is cached";
        var old = _asts[module];
        var loaded = _loaded[module];
        if (parsed.Span.File != old.Span.File) return "the new tree is of another file";
        // a length a name stands for is folded by the resolver, which does not read the new tree
        if (NamesLength(loaded) || NamesLength(parsed)) return "the module names the length of an inline array";
        // what a computed length is made of may be any function's body
        if (KnownLengths.Count > 0 || PendingLengths.Count > 0) return "a length is computed by the program";
        // what the reader and the resolver said of the module (no check said it, so no check says it again) stands at places of the old text
        for (var i = 0; i < _de.Count; i++)
            if (_de.HomeAt(i) is null && !DiagnosticEngine.IsReaderCode(_de.Diagnostics[i].Code) && _de.LayerAt(i) != Sema.TypeChecker.CoherenceLayer && (_de.Diagnostics[i].Span.File == old.Span.File
                    || (_de.Diagnostics[i].Labels ?? []).Any(l => l.Span.File == old.Span.File)))
                return "the module has a message of the reader or the resolver";
        // other modules hold what a use of such a function expanded, made of the nodes of its body: those nodes must stay
        if (Sema.NodeText.HasExpanded(old, types.IsMetaDefault)) return "the module has a function that is expanded where it is used";
        if (Sema.NodeText.Skeleton(loaded) != Sema.NodeText.Skeleton(parsed)) return "the declarations differ";
        // an import written in a body is the resolver's to bind and to count (a module that imports std.thread says what the program is): the body's own
        if (!AllImports(loaded).Select(Sema.NodeText.Of).SequenceEqual(AllImports(parsed).Select(Sema.NodeText.Of))) return "an import written in a function body changed";

        // The resolver took the conformances it writes blocks for off the lists of a type's interfaces; the new tree has them taken off in the same
        // places (the declarations are the same, so are the blocks)
        var fresh = parsed;
        var documented = new List<(Decl Taken, Decl Given)>();
        if (!ReferenceEquals(old, loaded))
        {
            if (old.Declarations.Length != loaded.Declarations.Length || old.Declarations.Length != parsed.Declarations.Length)
                return "the resolver changed the number of declarations";
            var decls = parsed.Declarations.ToArray();
            for (var k = 0; k < decls.Length; k++)
            {
                if (ReferenceEquals(old.Declarations[k], loaded.Declarations[k])) continue;
                var was = InterfacesOf(loaded.Declarations[k]);
                var kept = InterfacesOf(old.Declarations[k]);
                var now = InterfacesOf(parsed.Declarations[k]);
                if (was is null || kept is null || now is null || now.Length != was.Length) return "the resolver rewrote a declaration in a way this does not know";
                var rest = now.Where((_, i) => kept.Contains(was[i], ReferenceEqualityComparer.Instance)).ToArray();
                Decl replaced = parsed.Declarations[k] switch
                {
                    StructDecl x => x with { Interfaces = rest },
                    ClassDecl x => x with { Interfaces = rest },
                    EnumDecl x => x with { Interfaces = rest },
                    _ => parsed.Declarations[k],
                };
                if (ReferenceEquals(replaced, parsed.Declarations[k])) return "the resolver rewrote a declaration in a way this does not know";
                decls[k] = replaced;
                documented.Add((parsed.Declarations[k], replaced));
            }
            // the rewritten declarations hold what the read ones held
            fresh = parsed with { Declarations = decls, MayHoldConstants = parsed.MayHoldConstants, MayNameLengths = parsed.MayNameLengths };
        }

        var map = new Dictionary<Node, Node>(ReferenceEqualityComparer.Instance);
        if (!Pair(old, fresh, map) || !Pair(loaded, parsed, map)) return "the trees are not alike";
        foreach (var (before, after) in map)
            if (before is BindingStmt was && after is BindingStmt now) now.FoldedNumber = was.FoldedNumber;

        // the blocks the resolver wrote for the module's types stand in files of their own, whose text is a function of the declarations
        // and so is the same; where they say they were written for is a place in the old text
        var places = new Dictionary<Span, Span>();
        foreach (var (before, after) in map) places.TryAdd(before.Span, after.Span);
        var moves = new List<(FileId File, Span At)>();
        foreach (var id in _sm.WrittenFor(old.Span.File))
        {
            var made = _sm.OriginOf(id)!.Value;
            if (!places.TryGetValue(made.At, out var now)) return "a block the resolver wrote was asked for at a place the trees do not share";
            moves.Add((id, now));
        }
        foreach (var (file, at) in moves) _sm.MoveOrigin(file, at);

        var seen = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        void Retarget(Symbol? symbol)
        {
            if (symbol is null || !seen.Add(symbol)) return;
            if (symbol.Declaration is { } d && map.TryGetValue(d, out var now)) symbol.Declaration = now;
            switch (symbol)
            {
                case TypeSymbol t:
                    foreach (var g in t.Generics) Retarget(g);
                    Retarget(t.SelfParam);
                    foreach (var m in t.Members.Symbols) Retarget(m);
                    break;
                case FunctionSymbol f:
                    foreach (var g in f.Generics) Retarget(g);
                    break;
                case GenericParamSymbol g:
                    g.Constraints = [.. g.Constraints.Select(c => map.TryGetValue(c, out var n) ? (TypeNode)n : c)];
                    break;
                case EnumVariantSymbol v:
                    foreach (var f in v.Fields) Retarget(f);
                    break;
            }
        }
        foreach (var member in module.Members.Symbols) Retarget(member);
        foreach (var block in Extensions.Blocks.Where(b => ReferenceEquals(b.Module, module)))
        {
            if (map.TryGetValue(block.Decl, out var decl)) block.Decl = (ExtendDecl)decl;
            foreach (var g in block.Generics) Retarget(g);
            foreach (var m in block.Methods) Retarget(m);
            foreach (var m in block.MethodScope.Symbols) Retarget(m);
        }
        binding.Retarget(old.Span.File, map);
        foreach (var (before, after) in map)
            if (binding.Resolve(before) is { } bound) binding.Bind(after, bound);
        // what the old trees were bound to is not asked again, and held by the table it would keep the old trees alive: every edit would leave one behind
        var gone = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Node>([old, loaded]);
        while (pending.Count > 0)
        {
            var n = pending.Pop();
            if (!gone.Add(n)) continue;
            foreach (var c in Sema.NodeText.Children(n)) pending.Push(c);
        }
        binding.Unbind(gone);
        if (documentation is not null) Documentation.Absorb(documentation);
        foreach (var (taken, given) in documented)
            if (Documentation.Of(taken) is { } doc) Documentation.Record(given, doc);
        Documentation.Forget(gone);
        // the symbol stands for the tree as it was read, with the conformances the resolver took off the lists: the tree a whole check leaves there
        module.Declaration = parsed;
        _asts[module] = fresh;
        _loaded[module] = parsed;
        return null;
    }

    /// <summary>
    /// Gives a module a tree whose declarations may differ and declares it again, by the phases of one module for this module alone.
    /// A symbol of the module that the new tree declares under the same name (a function: with the same header) is the same object
    /// afterwards, given the new declaration; what holds it holds it still. The symbols of names that are gone are left
    /// behind in what held them, and new names get new symbols. The old tree's bindings are dropped; the new tree's are made.
    /// The modules of <paramref name="also"/> keep their trees and their symbols and have their imports and the names of their types resolved again.
    /// </summary>
    /// <param name="parsed">The module read from the new text, with the file id the module has.</param>
    /// <param name="keepSymbols">Whether the symbols are kept (false: every symbol of the module is made anew, which is what a test of the
    /// kept ones compares with).</param>
    public void Redeclare(ModuleSymbol module, Module parsed, BindingResult binding, bool keepSymbols = true,
        IReadOnlyCollection<ModuleSymbol>? also = null, DocumentationTable? documentation = null, CancellationToken cancellation = default)
    {
        // what is written above the new declarations is in before the resolver runs: the declarations it rewrites are given the same
        if (documentation is not null) Documentation.Absorb(documentation);
        var resolver = new Resolver(this, _sm, _de, cancellation, null, into: binding);
        if (keepSymbols) resolver.KeepSymbolsOf(module);
        var others = new HashSet<ModuleSymbol>(also ?? [], ReferenceEqualityComparer.Instance);
        if (keepSymbols)
            foreach (var other in others) resolver.KeepImportsOf(other);
        else
            foreach (var other in others) other.Members.Remove(sym => sym is ExternalSymbol || sym is ImportBindingSymbol { Declaration: ImportDecl });
        var gone = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        // the trees of the module, and of the blocks the resolver wrote for it; the blocks that are declared again are given their new declarations
        var pending = new Stack<Node>();
        if (!ReferenceEquals(parsed, _loaded[module]))
        {
            pending.Push(_asts[module]);
            pending.Push(_loaded[module]);
        }
        foreach (var block in Extensions.Blocks.Where(b => ReferenceEquals(b.Module, module))) pending.Push(block.Decl);
        // an interface's Self is constrained by the interface itself, a node the resolver made and bound
        foreach (var itself in module.Members.Symbols.OfType<TypeSymbol>().Select(t => t.SelfParam).OfType<GenericParamSymbol>().SelectMany(g => g.Constraints)) pending.Push(itself);
        while (pending.Count > 0)
        {
            var n = pending.Pop();
            if (!gone.Add(n)) continue;
            foreach (var c in Sema.NodeText.Children(n)) pending.Push(c);
        }
        binding.Unbind(gone);
        binding.ForgetSynthesizedInterfacesOf(module);
        // the files the resolver wrote for the module's types stood for places of the old text: they are let go, and the run writes the ones it
        // needs again into them
        foreach (var id in _sm.WrittenFor(_asts[module].Span.File)) _sm.Retire(id);
        module.Members.Clear();
        module.Declaration = parsed;
        _asts[module] = parsed;
        _loaded[module] = parsed;
        resolver.Run(new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance) { module }, others);
        // what the run took over from the old nodes is given; what stands above them is not asked for again
        Documentation.Forget(gone);
    }

    /// <summary>
    /// The edit of a module that changed declarations as well, taken in place: the module is declared again with the symbols it keeps
    /// (<see cref="Redeclare"/>), and where it declares a name it did not, or no longer one it did, the modules that import it have their imports
    /// and the names of their types resolved again. Returns <c>null</c> when it was done, and otherwise why it cannot be (nothing is touched
    /// then): the module is cached, native or of the library; the program has a message of the resolver (the phases over the whole program have
    /// nothing to take back then); the module has functions that are expanded where they are used, or writes the length of an inline array;
    /// a module passes the module on with <c>pub import</c>, or the module passes others on in another way than before; an interface the importers may name changed. <paramref name="afterTheSwap"/>
    /// says why the program must be checked whole when the resolver said something of the new text, which it cannot take back.
    /// </summary>
    public string? TryReplaceDeclarations(ModuleSymbol module, Module parsed, BindingResult binding, Sema.TypeResult types,
        out string? afterTheSwap, DocumentationTable? documentation = null)
    {
        afterTheSwap = null;
        if (IsCached(module) || IsNative(module) || module.FullName.StartsWith("std.", StringComparison.Ordinal)) return "the module is cached, native or of the library";
        var old = _asts[module];
        var loaded = _loaded[module];
        if (parsed.Span.File != old.Span.File) return "the new tree is of another file";
        var messages = _de.Count;
        for (var i = 0; i < messages; i++)
            if (_de.HomeAt(i) is null && !DiagnosticEngine.IsReaderCode(_de.Diagnostics[i].Code) && _de.LayerAt(i) != Sema.TypeChecker.CoherenceLayer) return "the program has a message of the resolver";
        if (Sema.NodeText.HasExpanded(old, types.IsMetaDefault) || Sema.NodeText.HasExpanded(parsed, types.IsMetaDefault))
            return "the module has a function that is expanded where it is used";

        var importers = _modules.Where(m => !ReferenceEquals(m, module) && !IsCached(m)
            && AllImports(_asts[m]).Any(imp => ImportedModules(m, imp).Contains(module))).ToList();
        if (importers.Any(m => AllImports(_asts[m]).Any(imp => imp.IsPublic && ImportedModules(m, imp).Contains(module))))
            return "a module passes the module on";
        // what the module passes on with `pub import` is what its importers read through it: another set of them is for the importers to resolve again
        if (PassedOn(loaded) != PassedOn(parsed)) return "the module passes other modules on";
        var before = TopLevelKeys(loaded);
        var after = TopLevelKeys(parsed);
        var also = before.SetEquals(after) ? [] : importers;
        if (also.Count > 0 && InterfaceTexts(loaded) != InterfaceTexts(parsed)) return "an interface the importers may name changed";

        var numbers = ConstantLengths.Numbers(old);
        Redeclare(module, parsed, binding, true, also, documentation);
        ConstantLengths.FoldModule(this, _de, module);
        for (var i = messages; i < _de.Count; i++)
            if (_de.HomeAt(i) is null && !DiagnosticEngine.IsReaderCode(_de.Diagnostics[i].Code))
            {
                afterTheSwap = "the resolver says something of the new text";
                break;
            }
        // another module's length can be made of a number that changed here
        if (HasNamedLengths && ConstantLengths.Numbers(_asts[module]) != numbers) afterTheSwap = "a constant changed that a length may name";
        if (KnownLengths.Count > 0 || PendingLengths.Count > 0) afterTheSwap = "a length is computed by the program";
        return null;
    }

    /// <summary>Whether any module writes a length by a name.</summary>
    internal bool HasNamedLengths { get; set; }

    /// <summary>The values the compiler computed for constants a length names, before this
    /// compilation of the same sources.</summary>
    public IReadOnlyDictionary<LengthKey, ComputedLength> KnownLengths { get; init; } =
        new Dictionary<LengthKey, ComputedLength>();

    /// <summary>The lengths whose constant has still to be computed.</summary>
    public List<PendingLength> PendingLengths { get; } = [];

    /// <summary>The constants a length took a computed value from, with that value.</summary>
    public List<(BindingStmt Constant, long Value)> ComputedConstants { get; } = [];

    /// <summary>Every constant a length was read from, with the number read.</summary>
    public List<(BindingStmt Constant, long Value)> ReadConstants { get; } = [];

    private static bool NamesLength(Module tree)
    {
        if (!tree.MayNameLengths && !tree.MayHoldConstants) return false;
        // a constant of a block named as a value argument is folded as a length is: by the resolver's walk
        var locals = new HashSet<string>(StringComparer.Ordinal);
        var arguments = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<Node>([tree]);
        while (pending.Count > 0)
        {
            var n = pending.Pop();
            if (n is ArrayType { LengthName: not null }) return true;
            if (n is Block block)
                foreach (var statement in block.Statements)
                    if (statement is BindingStmt { IsConst: true } constant) locals.Add(constant.Name);
            if (n is NamedType { IsArgument: true, TypeArguments.Length: 0, Path: [var name] }) arguments.Add(name);
            if (n is BinaryExpr { Operator: BinaryOp.Mul, Left: ArrayLitExpr { Elements.Length: 1 }, Right: IdentifierExpr count })
                arguments.Add(count.Name);
            foreach (var c in Sema.NodeText.Children(n)) pending.Push(c);
        }
        return locals.Overlaps(arguments);
    }

    private static string PassedOn(Module tree) => string.Join("\n", AllImports(tree).Where(i => i.IsPublic).Select(Sema.NodeText.Skeleton));

    /// <summary>What a module's declarations are called by: the keys the symbols are taken again by (a type or a constant by its name, a function by its header).</summary>
    private static HashSet<string> TopLevelKeys(Module tree)
    {
        var keys = new HashSet<string>();
        foreach (var decl in tree.Declarations)
            switch (decl)
            {
                case StructDecl or ClassDecl or EnumDecl or InterfaceDecl or TypeAliasDecl: keys.Add("T:" + ((INamedDecl)decl).Name); break;
                case FunctionDecl fn: keys.Add("F:" + Sema.NodeText.Skeleton(fn)); break;
                case GlobalBindingDecl g: keys.Add("G:" + g.Binding.Name); break;
            }
        return keys;
    }

    private static string InterfaceTexts(Module tree) =>
        string.Join("\n", tree.Declarations.OfType<InterfaceDecl>().Select(Sema.NodeText.Skeleton));

    private static TypeNode[]? InterfacesOf(Decl decl) => decl switch
    {
        StructDecl s => s.Interfaces,
        ClassDecl c => c.Interfaces,
        EnumDecl e => e.Interfaces,
        _ => null,
    };

    private static bool Pair(Node before, Node after, Dictionary<Node, Node> map)
    {
        if (before.GetType() != after.GetType()) return false;
        map[before] = after;
        // a function's body is the one thing an edit may have changed; its nodes are the check's to bind again
        List<Node> Kids(Node n) => [.. Sema.NodeText.Children(n).Where(c => !(n is FunctionDecl f && ReferenceEquals(c, f.Body)))];
        var (a, b) = (Kids(before), Kids(after));
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!Pair(a[i], b[i], map)) return false;
        return true;
    }

    /// <summary>The symbols of the program that stand for a node of <paramref name="module"/>'s file which is no node of its tree: what
    /// a module replaced without <see cref="TryReplaceBodies"/> leaves behind.</summary>
    public IReadOnlyList<Symbol> StaleSymbols(ModuleSymbol module)
    {
        var file = AstOf(module).Span.File;
        var current = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Node>();
        stack.Push(AstOf(module));
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!current.Add(n)) continue;
            foreach (var c in Sema.NodeText.Children(n)) stack.Push(c);
        }
        var stale = new List<Symbol>();
        var seen = new HashSet<Symbol>(ReferenceEqualityComparer.Instance);
        void Visit(Symbol? s)
        {
            if (s is null || !seen.Add(s)) return;
            if (s.Declaration is { } d && d.Span.File == file && !current.Contains(d)) stale.Add(s);
            switch (s)
            {
                case TypeSymbol t:
                    foreach (var g in t.Generics) Visit(g);
                    foreach (var m in t.Members.Symbols) Visit(m);
                    break;
                case FunctionSymbol f:
                    foreach (var g in f.Generics) Visit(g);
                    break;
                case EnumVariantSymbol v:
                    foreach (var f in v.Fields) Visit(f);
                    break;
            }
        }
        foreach (var m in _modules)
            foreach (var s in m.Members.Symbols) Visit(s);
        foreach (var block in Extensions.Blocks)
        {
            if (block.Decl.Span.File == file && !current.Contains(block.Decl)) stale.Add(block.Methods.FirstOrDefault() ?? (Symbol)module);
            foreach (var m in block.Methods) Visit(m);
        }
        return stale;
    }

    public ModuleSymbol? FindModule(string[] path) =>
        _modules.FirstOrDefault(m => m.Path.Length == path.Length && m.Path.SequenceEqual(path));

    /// <summary>
    /// The modules in the order their globals are initialized: every module AFTER the ones it
    /// imports.
    ///
    /// <para><see cref="Modules"/> is discovery order — the entry file, then what its imports
    /// pulled in, breadth first. Initializing in that order made a third module decide whether a
    /// second one compiles: <c>b</c> reading a global of <c>a</c> was fine when the entry imported
    /// <c>a</c> first and an error otherwise, including when <c>b</c> was compiled on its own.
    /// The import IS the dependency statement, and it is already there to be read.</para>
    ///
    /// <para>A depth-first post-order over the import edges, seeded with the modules the compiler
    /// binds WITHOUT an import (§4.4): those are dependencies too, they are simply not written
    /// down, and a program that never names <c>std.string</c> still reaches it through an
    /// f-string.</para>
    ///
    /// <para>A CYCLE cannot be ordered, and the resolver already refuses one
    /// (<c>LYR-RES0005</c>). The guard below is not tolerance, then, but survival: the sema runs
    /// on the broken graph anyway — one error does not stop the pass that would report the next
    /// twenty — and a walk that recursed into a cycle would hang instead of letting the diagnostic
    /// through.</para>
    ///
    /// <para>Deterministic: the walk follows this list and each module's declarations, so the same
    /// input yields the same order and therefore the same C.</para>
    /// </summary>
    public IReadOnlyList<ModuleSymbol> InitializationOrder()
    {
        var order = new List<ModuleSymbol>(_modules.Count);
        var seen = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);

        foreach (var path in WellKnownModules)
            if (FindModule(path) is { } wellKnown)
                Visit(wellKnown);

        foreach (var module in _modules) Visit(module);
        return order;

        void Visit(ModuleSymbol module)
        {
            // Already placed, or standing on the stack above us — which is the cycle, and the
            // reason this is an Add-once guard rather than a three-colour walk.
            if (!seen.Add(module)) return;
            // the imports may stand anywhere in a module, so finding them walks it whole
            CompilerPosition.Check();

            if (CachedImportsOf is not null && IsCached(module) && CachedImportsOf(module) is { } known)
                foreach (var imported in known) Visit(imported);
            else
                foreach (var import in AllImports(AstOf(module)))
                    foreach (var imported in ImportedModules(module, import))
                        Visit(imported);

            order.Add(module);
        }
    }

    /// <summary>Resolves every module and returns the binding side table. Errors go to the
    /// diagnostic engine as LYR-RES####. With <paramref name="only"/> the phases of one module run for those modules alone; the phases
    /// over the whole program run as always.</summary>
    public BindingResult Resolve(CancellationToken cancellation = default, BindingResult? cachedBinding = null, IReadOnlySet<ModuleSymbol>? only = null)
    {
        cancellation.ThrowIfCancellationRequested();
        LoadImportedModules();
        cancellation.ThrowIfCancellationRequested();
        return new Resolver(this, _sm, _de, cancellation, cachedBinding).Run(only);
    }
}

/// <summary>What the imports of a module's tree are, found once per tree (<see cref="Compilation.AllImports"/>).</summary>
internal static class TreeImports
{
    public static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Module, ImportDecl[]> Of = new();
}
