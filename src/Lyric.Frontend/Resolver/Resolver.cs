using Lyric.AST;
using Lyric.Parsing;
using Lyric.Core;

namespace Lyric.Resolver;

/// <summary>
/// Name resolution in three passes:
///   1. Declare: register all top-level symbols and type members, using the two-pass principle for
///      forward references, and report duplicates.
///   2. Resolve imports: find the target module in the compilation (otherwise external and
///      opaque), bring the names into the module scope, check visibility, detect cycles.
///   3. Bind type names in signatures and fields, recording the result in the
///      <see cref="BindingResult"/> side table.
/// </summary>
public sealed class Resolver
{
    private readonly Compilation _comp;
    private readonly DiagnosticEngine _de;
    private readonly BindingResult _binding;

    private readonly SourceManager _sm;
    private readonly CancellationToken _cancellation;
    private readonly ImportBinder _importBinder;

    /// <summary>The module whose declarations pass 3 binds: where a type path is named FROM.</summary>
    private ModuleSymbol? _module;

    public Resolver(Compilation comp, SourceManager sm, DiagnosticEngine de, CancellationToken cancellation = default,
        BindingResult? cachedBinding = null, BindingResult? into = null)
    {
        _comp = comp;
        _de = de;
        _sm = sm;
        _cancellation = cancellation;
        _binding = into ?? new BindingResult(cachedBinding);
        _importBinder = new ImportBinder(comp, sm, de, ResolveImports, onBinding: null, isLocalScope: false, reuse: ReuseImport);
    }

    /// <summary>Tight identifier span for a declaration when available.</summary>
    internal static Span NameSpanOf(Node node) => node switch
    {
        INamedDecl n when n.NameSpan.File.IsValid => n.NameSpan,
        GlobalBindingDecl g when g.Binding.NameSpan.File.IsValid => g.Binding.NameSpan,
        StaticBindingDecl sb when sb.Binding.NameSpan.File.IsValid => sb.Binding.NameSpan,
        ImportDecl { Clause: ImportAlias alias } => alias.Span,
        _ => node.Span,
    };

    /// <summary>The "first declared here" secondary label for a duplicate, or null when the first
    /// claimant has no source (a builtin, a synthetic symbol).</summary>
    private static IReadOnlyList<LabeledSpan>? PreviousDeclarationLabels(SymbolTable scope, string name) =>
        scope.LookupLocal(name)?.Declaration is { } previous && NameSpanOf(previous).File.IsValid
            ? [new LabeledSpan(NameSpanOf(previous), "first declared here")]
            : null;

    /// <summary>The program resolved whole: every module that is not cached.</summary>
    public BindingResult Run() => Run(null);

    /// <summary>
    /// The program resolved, the phases of one module run for the modules in <paramref name="only"/> (all of them when it is
    /// null) and for none that is cached. The phases over the whole program run over every module when no set is given. For a set: the blocks for inline
    /// arrays are not written again (the whole run wrote them), the single namespace is checked for these modules, an import cycle is looked for
    /// from them, and the targets of the extension blocks are resolved for the blocks they declare; the index of the blocks is built again either way.
    /// </summary>
    internal BindingResult Run(IReadOnlySet<ModuleSymbol>? only, IReadOnlySet<ModuleSymbol>? also = null)
    {
        // the modules that are declared again are the set; the modules of <also> are not declared again, their imports and the names of
        // their types are resolved again
        var resolved = only is null || also is null || also.Count == 0 ? only : new HashSet<ModuleSymbol>(only.Concat(also), ReferenceEqualityComparer.Instance);
        void EachModule(Action<ModuleSymbol> phase, IReadOnlySet<ModuleSymbol>? within)
        {
            foreach (var module in _comp.Modules)
            {
                _cancellation.ThrowIfCancellationRequested();
                if (!_comp.IsCached(module) && (within is null || within.Contains(module))) phase(module);
            }
        }
        // the imports of the modules left out are in place; a module the imports of one in the set reach is not resolved again
        if (resolved is not null)
            foreach (var module in _comp.Modules)
                if (!resolved.Contains(module)) _importsResolved.Add(module);
        _blockPhase = 0;
        EachModule(DeclareModule, only);
        _cancellation.ThrowIfCancellationRequested();
        // the blocks for the inline arrays a program writes are written once, by the whole run: a module taken up again writes none
        _blockPhase = 1;
        ConstantLengths.Fold(_comp, _de);
        if (only is null) SynthesizeInlineArrays();
        _blockPhase = 2;
        EachModule(ResolveImports, resolved);
        CheckOneNamespace(resolved);
        DetectImportCycles(resolved);
        EachModule(SynthesizeImplied, only);
        // the blocks the module had and neither the declarations nor the synthesis wrote again are gone from the registry
        if (only is not null)
        {
            foreach (var module in only) DropBlocksNotTaken(module);
            // and the blocks are in the order a whole run writes them in
            var index = _comp.Modules.Select((m, i) => (m, i)).ToDictionary(x => x.m, x => x.i, ReferenceEqualityComparer.Instance);
            _comp.Extensions.Sort(_comp.CachedExtensionCount, b => (b.Phase, index.GetValueOrDefault(b.Module), b.Sequence));
        }
        EachModule(BindTypeNames, resolved);
        ResolveExtensionTargets(resolved);
        _comp.Extensions.BuildIndex();
        return _binding;
    }

    /// <summary>
    /// An inline array is <c>Equatable</c> and <c>Hashable</c> where its element is,
    /// and <c>Debug</c> and <c>Display</c> as an array is:
    /// for every length the program writes — in any module,
    /// std's among them — a block of each, synthesized as source into std.core as the conformances
    /// of a type are. A block over a generic length cannot be written (no generic constant);
    /// one over a written length can, and no other block targets an inline array. A
    /// length nobody compares or hashes costs nothing: the lowering takes what is reached. A fault
    /// in a block is pointed at the first place the length was written.
    /// </summary>
    private void SynthesizeInlineArrays()
    {
        var core = _comp.Modules.FirstOrDefault(m => m.FullName == "std.core");
        if (core is null) return;
        var declared = _comp.AstOf(core).Declarations.OfType<InterfaceDecl>().Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        if (!declared.Contains("Equatable") || !declared.Contains("Hashable") || !declared.Contains("Hasher")) return;
        var shows = declared.Contains("Debug") && declared.Contains("Display");

        var lengths = new SortedDictionary<int, Span>();
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module)) continue;
            var pending = new Stack<Node>();
            pending.Push(_comp.AstOf(module));
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                if (node is ArrayType { Length: { } n } && !_comp.CachedInlineArrayLengths.Contains(n) && !lengths.ContainsKey(n))
                    lengths[n] = node.Span;
                foreach (var child in AstChildren.Of(node)) pending.Push(child);
            }
        }
        foreach (var (n, at) in _comp.ArgumentLengths)
            if (!_comp.CachedInlineArrayLengths.Contains(n) && !lengths.ContainsKey(n)) lengths[n] = at;
        foreach (var (n, at) in lengths)
        {
            var text = $$"""
                extend<T :: [Equatable]> T[{{n}}] :: [Equatable] {
                    fn equals(o: T[{{n}}]): bool {
                        var i = 0;
                        while (i < {{n}}) {
                            if (this[i] != o[i]) {
                                return false;
                            }
                            i += 1;
                        }
                        return true;
                    }
                }

                extend<T :: [Hashable]> T[{{n}}] :: [Hashable] {
                    fn hash<H :: [Hasher]>(&h: H): void {
                        var i = 0;
                        while (i < {{n}}) {
                            this[i].hash(&h);
                            i += 1;
                        }
                    }
                }

                """;
            // Clone element by element: std.core's Clone default clones each field with
            // 'clone()', where the provisional synthesis unrolled an inline array itself. After the
            // two above, so their lines stay as they were.
            if (declared.Contains("Clone"))
                text += $$"""
                    extend<T :: [Clone]> T[{{n}}] :: [Clone] {
                        fn clone(): T[{{n}}] {
                            var out = this;
                            var i = 0;
                            while (i < {{n}}) {
                                out[i] = this[i].clone();
                                i += 1;
                            }
                            return out;
                        }
                    }

                    """;
            Declare(_sm.AddSynthesized($"<synthesized Equatable and Hashable for T[{n}]>", text, at,
                $"in the 'Equatable' and 'Hashable' synthesized for 'T[{n}]'"));
            if (!shows) continue;

            // Debug and Display as an array's: `[1, 2]`,
            // each element in its debug text, the display text the same. A source of its own, so
            // the first one's name — in the #line of a lowered 'equals' — stays as it was.
            var shown = $$"""
                extend<T :: [Debug]> T[{{n}}] :: Debug & Display {
                    fn debug(): string {
                        let out = StringBuilder.new();
                        this.debugTo(out);
                        return out.toString();
                    }

                    fn debugTo(out: StringBuilder): void {
                        out.appendChar('[');
                        var i = 0;
                        while (i < {{n}}) {
                            if (i > 0) {
                                out.appendStr(", ");
                            }
                            this[i].debugTo(out);
                            i += 1;
                        }
                        out.appendChar(']');
                    }

                    fn show(): string {
                        return this.debug();
                    }

                    fn showTo(out: StringBuilder): void {
                        this.debugTo(out);
                    }
                }

                """;
            Declare(_sm.AddSynthesized($"<synthesized Debug and Display for T[{n}]>", shown, at,
                $"in the 'Debug' and 'Display' synthesized for 'T[{n}]'"));
        }

        void Declare(FileId id)
        {
            foreach (var synthesized in new Parser(_sm, id, _de).ParseModule().Declarations)
                if (synthesized is ExtendDecl block)
                {
                    _comp.InlineArrayBlocks.Add(block);
                    DeclareExtend(core, block, implicitly: true);
                }
        }
    }

    // --- pass 1: declaring ---

    private void DeclareModule(ModuleSymbol module)
    {
        // a copy: the synthesis replaces a declaration by one without its synthesized interfaces,
        // and that must not reach the loaded tree, which a rebuild after a macro round resolves
        // again
        var declarations = _comp.AstOf(module).Declarations.ToArray();
        // Without a library there is nothing a block could conform to: a check of the resolver alone.
        var core = _comp.Modules.Any(m => m.FullName == "std.core");
        for (var k = 0; k < declarations.Length; k++)
        {
            var before = declarations[k];
            declarations[k] = core ? Synthesize(module, before) : before;
            if (!ReferenceEquals(declarations[k], before))
                _comp.ReplaceAst(module, _comp.AstOf(module) with { Declarations = declarations });
            var decl = declarations[k];
            switch (decl)
            {
                case StructDecl s: DeclareType(module, s.Name, TypeSymbolKind.Struct, Vis(s.Visibility), s.Generics, s.Members, s); break;
                case ClassDecl c: DeclareType(module, c.Name, TypeSymbolKind.Class, Vis(c.Visibility), c.Generics, c.Members, c); break;
                case EnumDecl e: DeclareEnum(module, e); break;
                case InterfaceDecl i: DeclareInterface(module, i); break;
                case TypeAliasDecl a:
                {
                    // The alias's own scope holds its parameters, under the module's: the
                    // aliased type and a parameter's default are bound there.
                    var aliasSymbol = TakeType(module, a.Name, TypeSymbolKind.Alias, Vis(a.Visibility), a, a.Generics);
                    var aliasScope = aliasSymbol.Members;
                    DeclareGenerics(aliasScope, aliasSymbol.Generics);
                    DeclareTop(module, aliasSymbol, a);
                    break;
                }
                case FunctionDecl fn:
                    DeclareTop(module, Fn(module.Members, fn, fn.Visibility), fn);
                    break;
                case GlobalBindingDecl g:
                    DeclareTop(module, TakeGlobal(module.Members, g.Binding.Name, Vis(g.Visibility), g), g);
                    break;
                case ExtendDecl ex: DeclareExtend(module, ex); break;
                // ImportDecl → Pass 2; ErrorDecl → skip
            }
        }
    }

    /// <summary>
    /// The conformances an interface of the program implies for a type that lists it (05 §14
    /// rule 5): <c>struct Start :: [Args]</c> under
    /// <c>interface Args :: [Default]</c> has <c>default</c> synthesized as <c>:: [Default]</c>
    /// would — after the imports, since the interface may be another module's. The compiler
    /// writes <c>Default</c> and <c>Display</c>; the std.core defaults a parent brings are
    /// inherited as every default is (05 §1 rule 3) and need no block. The listed node stays in
    /// the type's list: the block adds to what the list implies.
    /// </summary>
    private readonly HashSet<(ModuleSymbol Module, string Type, string Interface)> _synthesized = new();

    private readonly List<(ModuleSymbol Module, string OwnerName, TypeNode Node)> _synthesizedConformanceNodes = new();

    /// <summary>Whether the type's module gives it the interface in a block of its own — written,
    /// or synthesized in pass 1 for the listed node, which then left the list.</summary>
    private bool GivenByABlock(ModuleSymbol module, string type, string iface) =>
        _synthesized.Contains((module, type, iface))
        || _comp.AstOf(module).Declarations.OfType<ExtendDecl>().Any(ex =>
            ex.Target is NamedType { Path: var path } && path[^1] == type
            && ex.Interfaces.Any(n => n is NamedType { Path: [var only] } && only == iface));

    private void SynthesizeImplied(ModuleSymbol module)
    {
        foreach (var decl in _comp.AstOf(module).Declarations)
        {
            string name; GenericParam[] generics; TypeNode[] interfaces; FieldDecl[] fields; EnumVariant[]? variants; IEnumerable<FunctionDecl> methods;
            switch (decl)
            {
                case StructDecl s: (name, generics, interfaces, fields, variants, methods) = (s.Name, s.Generics, s.Interfaces, s.Members.OfType<FieldDecl>().ToArray(), null, s.Members.OfType<FunctionDecl>()); break;
                case ClassDecl c: (name, generics, interfaces, fields, variants, methods) = (c.Name, c.Generics, c.Interfaces, c.Members.OfType<FieldDecl>().ToArray(), null, c.Members.OfType<FunctionDecl>()); break;
                case EnumDecl e: (name, generics, interfaces, fields, variants, methods) = (e.Name, e.Generics, e.Interfaces, [], e.Variants, e.Methods); break;
                default: continue;
            }
            var implied = new List<(string Interface, TypeNode Via)>();
            var visited = new HashSet<TypeSymbol>(ReferenceEqualityComparer.Instance);
            foreach (var node in interfaces.OfType<NamedType>())
                if (ResolveTypePath(node, module.Members) is { } found && Unwrapped(found) is TypeSymbol { Kind: TypeSymbolKind.Interface } iface)
                    CollectImplied(iface, node, implied, visited);
            implied.RemoveAll(i => GivenByABlock(module, name, i.Interface));
            if (implied.Count == 0) continue;
            foreach (var request in Synthesis.ImpliedRequests(implied, interfaces, methods))
            {
                var text = Synthesis.Block(request, name, generics, fields, variants, decl is ClassDecl, _sm, out var refusal, out var offendingField);
                if (text is null)
                {
                    var primary = offendingField?.NameSpan.File.IsValid == true
                        ? offendingField.NameSpan
                        : request.Node?.Span ?? NameSpanOf(decl);
                    _de.Report(new Diagnostic("LYR-SEM0135", Severity.Error, primary,
                        $"'{request.Interface}' is not synthesized for '{name}': {refusal} — write the member")
                    {
                        Labels = offendingField is not null && request.Node is { Span.File.IsValid: true }
                            ? [new LabeledSpan(request.Node.Span, $"'{request.Interface}' conformance requested here")]
                            : null,
                    });
                    continue;
                }
                var id = AddBlockFile($"<synthesized {request.Interface} for {module.FullName}.{name}>", text,
                    request.Node?.Span ?? decl.Span, $"in the '{request.Interface}' synthesized for '{name}'");
                var parsed = new Parser(_sm, id, _de).ParseModule();
                foreach (var synthesized in parsed.Declarations)
                    if (synthesized is ExtendDecl block) DeclareExtend(module, Synthesis.WithCoreNames(block, request));
            }
        }
    }

    /// <summary>A file for a block the resolver writes: in a run for one module the file of the same name from before is written again.</summary>
    private FileId AddBlockFile(string name, string text, Span at, string label) =>
        _pool is null ? _sm.AddSynthesized(name, text, at, label) : _sm.ReuseSynthesized(name, text, at, label);

    /// <summary>The family's compiler-written interfaces among the parents of <paramref name="iface"/>,
    /// through the whole chain, each with the listed node it came by.</summary>
    private void CollectImplied(TypeSymbol iface, TypeNode via, List<(string Interface, TypeNode Via)> implied, HashSet<TypeSymbol> visited)
    {
        if (!visited.Add(iface) || iface.Declaration is not InterfaceDecl decl) return;
        var scope = iface.Members;
        foreach (var parentNode in decl.Interfaces.OfType<NamedType>())
        {
            if (ResolveTypePath(parentNode, scope) is not { } found || Unwrapped(found) is not TypeSymbol { Kind: TypeSymbolKind.Interface } parent) continue;
            if (parent.Home?.FullName == "std.core" && parent.Name is "Default" or "Display") implied.Add((parent.Name, via));
            CollectImplied(parent, via, implied, visited);
        }
    }

    /// <summary>What an import binding stands for, through every re-export.</summary>
    private static Symbol Unwrapped(Symbol symbol)
    {
        while (symbol is ImportBindingSymbol { Target: { } target }) symbol = target;
        return symbol;
    }

    /// <summary>
    /// Conformance synthesis for one type declaration: every listed interface of the
    /// family without its member written, and <c>Debug</c> unasked, become an extend block of
    /// this module — written as source, parsed, declared like any block — and the listed node
    /// leaves the type's own list (one conformance per type and interface). The
    /// declaration comes back without those nodes; the AST holds the result.
    /// </summary>
    private Decl Synthesize(ModuleSymbol module, Decl decl)
    {
        string name; GenericParam[] generics; TypeNode[] interfaces; FieldDecl[] fields; EnumVariant[]? variants; IEnumerable<FunctionDecl> methods;
        switch (decl)
        {
            case StructDecl s: (name, generics, interfaces, fields, variants, methods) = (s.Name, s.Generics, s.Interfaces, s.Members.OfType<FieldDecl>().ToArray(), null, s.Members.OfType<FunctionDecl>()); break;
            case ClassDecl c: (name, generics, interfaces, fields, variants, methods) = (c.Name, c.Generics, c.Interfaces, c.Members.OfType<FieldDecl>().ToArray(), null, c.Members.OfType<FunctionDecl>()); break;
            case EnumDecl e: (name, generics, interfaces, fields, variants, methods) = (e.Name, e.Generics, e.Interfaces, [], e.Variants, e.Methods); break;
            default: return decl;
        }
        var requests = Synthesis.RequestsOf(interfaces, methods, decl is ClassDecl);
        if (requests.Count == 0) return decl;
        // A declaration the parser could not read whole gets nothing synthesized: its fields are what
        // the recovery left — a ':' or a keyword taken as a name —, and a block written over them failed
        // to parse five times over, ahead of the parser's own errors. The engine's
        // own rule would not catch it: a synthesized member's errors stand in its own file.
        if (_de.IsUnparsed(decl.Span)) return decl;

        var taken = new HashSet<TypeNode>(ReferenceEqualityComparer.Instance);
        foreach (var request in requests)
        {
            _synthesized.Add((module, name, request.Interface));
            var text = Synthesis.Block(request, name, generics, fields, variants, decl is ClassDecl, _sm, out var refusal, out var offendingField);
            if (text is null)
            {
                var primary = offendingField?.NameSpan.File.IsValid == true
                    ? offendingField.NameSpan
                    : request.Node?.Span ?? NameSpanOf(decl);
                _de.Report(new Diagnostic("LYR-SEM0135", Severity.Error, primary,
                    request.Interface == "Identity" ? refusal!
                        : $"'{request.Interface}' is not synthesized for '{name}': {refusal} — write the member")
                {
                    Labels = offendingField is not null && request.Node is { Span.File.IsValid: true }
                        ? [new LabeledSpan(request.Node.Span, $"'{request.Interface}' conformance requested here")]
                        : null,
                });
                if (request.Node is not null) taken.Add(request.Node);
                continue;
            }
            var id = AddBlockFile($"<synthesized {request.Interface} for {module.FullName}.{name}>", text,
                request.Node?.Span ?? decl.Span, $"in the '{request.Interface}' synthesized for '{name}'");
            var parsed = new Parser(_sm, id, _de).ParseModule();
            foreach (var synthesized in parsed.Declarations)
                if (synthesized is ExtendDecl block)
                    DeclareExtend(module, Synthesis.WithCoreNames(block, request), implicitly: request.Node is null);
            if (request.Node is not null) taken.Add(request.Node);
        }
        if (taken.Count == 0) return decl;
        foreach (var origNode in taken)
            _synthesizedConformanceNodes.Add((module, name, origNode));
        var kept = interfaces.Where(n => !taken.Contains(n)).ToArray();
        Decl replaced = decl switch
        {
            StructDecl s => s with { Interfaces = kept },
            ClassDecl c => c with { Interfaces = kept },
            EnumDecl e => e with { Interfaces = kept },
            _ => decl,
        };
        if (!ReferenceEquals(replaced, decl) && _comp.Documentation.Of(decl) is { } doc)
            _comp.Documentation.Record(replaced, doc);
        return replaced;
    }

    // An extend block: its methods get their own FunctionSymbol in a block scope
    // (parent = module scope), so `T` and free names resolve. The target type is bound in pass 3.
    // No new top-level symbol; the methods live only in the ExtensionRegistry.
    private void DeclareExtend(ModuleSymbol module, ExtendDecl ex, bool implicitly = false)
    {
        // a block the module declared before, with the same target and conformances, is the same block with its parts given again
        ExtensionBlock? before = null;
        if (_pool is not null && _pool.Remove((module.Members, BlockKey(ex, _blockOrdinals)), out var old) && old is ExtensionBlock taken)
        {
            before = taken;
            taken.MethodScope.Clear();
        }
        var methodScope = before?.MethodScope ?? new SymbolTable(module.Members);
        // The block's own parameters stand in its scope, so the target and every
        // signature may name them.
        var blockGenerics = MakeGenerics(before ?? (object)ex, ex.Generics);
        DeclareGenerics(methodScope, blockGenerics);
        var methods = new List<FunctionSymbol>();
        foreach (var fn in ex.Methods)
        {
            var fsym = Fn(methodScope, fn, ExtensionWord(ex, fn));
            fsym.Home = module;
            if (methodScope.TryDeclare(fsym)) methods.Add(fsym);
            else _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, NameSpanOf(fn),
                $"'{fn.Name}' is already declared in this extend block")
            {
                Labels = PreviousDeclarationLabels(methodScope, fn.Name),
            });
        }
        foreach (var t in ex.Types)
            if (!methodScope.TryDeclare(TakeAssociated(methodScope, t, null)))
                _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, NameSpanOf(t),
                    $"'{t.Name}' is already declared in this extend block")
                {
                    Labels = PreviousDeclarationLabels(methodScope, t.Name),
                });
        // A block's constants (05 §6), as visible as its methods would be.
        foreach (var sb in ex.Statics)
        {
            var constant = TakeGlobal(methodScope, sb.Binding.Name, Vis(ExtensionWord(ex, sb.Visibility)), sb);
            constant.Home = module;
            if (!methodScope.TryDeclare(constant))
                _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, NameSpanOf(sb),
                    $"'{sb.Binding.Name}' is already declared in this extend block")
                {
                    Labels = PreviousDeclarationLabels(methodScope, sb.Binding.Name),
                });
        }
        if (before is not null)
        {
            before.Refill(ex, methods.ToArray(), blockGenerics, implicitly);
            before.Phase = _blockPhase;
            before.Sequence = ++_blockSequence;
            _takenBlocks.Add(before);
        }
        else
        {
            var block = new ExtensionBlock(ex, module, methodScope, methods.ToArray())
                { Generics = blockGenerics, IsImplicit = implicitly, Phase = _blockPhase, Sequence = ++_blockSequence };
            _takenBlocks.Add(block);
            _comp.Extensions.Add(block);
        }
    }

    private void DeclareType(ModuleSymbol module, string name, TypeSymbolKind kind, Visibility vis, GenericParam[] generics, Decl[] members, Decl decl)
    {
        var ts = TakeType(module, name, kind, vis, decl, generics);
        var scope = ts.Members;
        DeclareGenerics(scope, ts.Generics);
        scope.TryDeclare(TakeSelf(scope, ts, decl)); // 'Self' is the type itself
        DeclareTop(module, ts, decl);
        foreach (var m in members)
        {
            switch (m)
            {
                case FieldDecl f: DeclareMember(module, scope, TakeField(scope, f), f); break;
                case FunctionDecl fn: DeclareMember(module, scope, Fn(scope, fn, fn.Visibility), fn); break;
                case AssociatedTypeDecl t: DeclareMember(module, scope, TakeAssociated(scope, t, null), t); break;

                // A 'static let' is a type-bound constant, held as a GlobalSymbol because that is
                // what it is: an immutable binding without an instance, scoped to the type rather
                // than to the module.
                case StaticBindingDecl sb:
                    DeclareMember(module, scope, TakeGlobal(scope, sb.Binding.Name, Vis(sb.Visibility), sb), sb);
                    break;
            }
        }
    }

    private void DeclareEnum(ModuleSymbol module, EnumDecl e)
    {
        var ts = TakeType(module, e.Name, TypeSymbolKind.Enum, Vis(e.Visibility), e, e.Generics);
        var scope = ts.Members;
        DeclareGenerics(scope, ts.Generics);
        scope.TryDeclare(TakeSelf(scope, ts, e));
        DeclareTop(module, ts, e);
        foreach (var v in e.Variants) DeclareMember(module, scope, TakeVariant(scope, v), v);
        foreach (var fn in e.Methods) DeclareMember(module, scope, Fn(scope, fn, fn.Visibility), fn);
        foreach (var t in e.Types) DeclareMember(module, scope, TakeAssociated(scope, t, null), t);
        // A constant of the enum, as of a struct or a class: a binding without an instance, in
        // the type's scope.
        foreach (var sb in e.Statics)
            DeclareMember(module, scope, TakeGlobal(scope, sb.Binding.Name, Vis(sb.Visibility), sb), sb);
    }

    private void DeclareInterface(ModuleSymbol module, InterfaceDecl i)
    {
        // 'Self' in an interface is the conforming type, a type parameter of the interface's own:
        // every use site binds it — the conformance to the implementer, the constraint
        // to the type parameter. In the interface's own bodies it is constrained by the interface
        // itself, so a default reaches its members as through any constraint and is monomorphized
        // per conformer. The constraint stands in no source: the node is made, and bound,
        // here.
        var ts = TakeType(module, i.Name, TypeSymbolKind.Interface, Vis(i.Visibility), i, i.Generics, withSelf: true);
        var scope = ts.Members;
        var generics = ts.Generics;
        var itself = new NamedType([i.Name],
            Array.ConvertAll(generics, g => (TypeNode)new NamedType([g.Name], [], i.NameSpan) { NameSpan = i.NameSpan }),
            i.NameSpan) { NameSpan = i.NameSpan };
        var self = ts.SelfParam!;
        self.Constraints = [itself];
        self.Declaration = i;
        scope.TryDeclare(self);
        self.SelfOf = ts;
        _binding.Bind(itself, ts);
        for (var k = 0; k < generics.Length; k++) _binding.Bind(itself.TypeArguments[k], generics[k]);
        DeclareGenerics(scope, ts.Generics);
        DeclareTop(module, ts, i);
        // An interface's members are as visible as the interface — a word of their
        // own is refused by the sema, and not read here — but for a private helper, which is
        // its module's: the interface's defaults call it, nothing else does.
        foreach (var fn in i.Members)
            DeclareMember(module, scope,
                Fn(scope, fn, fn.IsPrivateHelper ? fn.Visibility : i.Visibility), fn);
        foreach (var t in i.Types) DeclareMember(module, scope, TakeAssociated(scope, t, ts), t);
        // Its constants as visible as the interface, like its members.
        foreach (var sb in i.Statics)
            DeclareMember(module, scope, TakeGlobal(scope, sb.Binding.Name, Vis(i.Visibility), sb), sb);
    }

    private FunctionSymbol Fn(object container, FunctionDecl fn, VisibilityWord word)
    {
        FunctionSymbol Made() => new(fn.Name, Vis(word), fn.IsMut, fn, fn.IsStatic) { IsMacro = fn.IsMacro };
        // the header text is the key of a symbol taken again; a whole run has none to take and does not write it
        var symbol = _pool is null ? Made() : Take(container, "F:", Sema.NodeText.Skeleton(fn), Made,
            old => { old.Declaration = fn; old.Visibility = Vis(word); old.IsMut = fn.IsMut; old.IsStatic = fn.IsStatic; old.IsMacro = fn.IsMacro; });
        symbol.Generics = MakeGenerics(symbol, fn.Generics);
        return symbol;
    }

    /// <summary>
    /// The word a method of an <c>extend</c> block has: in a conformance block, none
    /// that narrows the conformance — it is visible wherever its type and its interface are, its
    /// methods with it; in an inherent block its own, else the block's, which is the default of
    /// the methods in it (<c>private extend Foo { … }</c>).
    /// </summary>
    private VisibilityWord ExtensionWord(ExtendDecl block, FunctionDecl fn) => ExtensionWord(block, fn.Visibility);

    private VisibilityWord ExtensionWord(ExtendDecl block, VisibilityWord written) =>
        block.Interfaces.Length > 0 ? VisibilityWord.Pub
        : written != VisibilityWord.None ? written
        : block.Visibility;

    private GenericParamSymbol[] MakeGenerics(object owner, GenericParam[] generics)
    {
        if (generics.Length == 0) return [];
        var result = new GenericParamSymbol[generics.Length];
        for (var i = 0; i < generics.Length; i++)
        {
            var g = generics[i];
            if (g.ValueType is { } value && value is not NamedType { Path: ["int"], TypeArguments.Length: 0 })
                _de.Report("LYR-SEM0245", Severity.Error, value.Span, "a value parameter is an 'int'");
            if (g.ValueType is not null && (g.Constraints.Length > 0 || g.Default is not null))
                _de.Report("LYR-SEM0245", Severity.Error, g.Span, "a value parameter has no constraint and no default yet");
            result[i] = _pool is null ? new GenericParamSymbol(g.Name, g.Constraints, g)
                : Take(owner, "g", $"{i}:{g.Name}", () => new GenericParamSymbol(g.Name, g.Constraints, g), old => { old.Declaration = g; old.Constraints = g.Constraints; old.UsedAsLength = false; });
        }
        return result;
    }

    // --- taking a symbol the module had before, so that it keeps its identity ---

    /// <summary>The symbols a module had, by the table or the symbol they stood in and a key (a type, a field, a global, a variant by its name; a function by its header, so that overloads stay apart).
    /// Null on a whole run, where nothing was there before. A symbol taken from it is the same object as before with what it stands for
    /// given again, so that everything that holds it holds it still.</summary>
    private Dictionary<(object Container, string Key), object>? _pool;

    private sealed class ContainerKey : IEqualityComparer<(object Container, string Key)>
    {
        public bool Equals((object Container, string Key) a, (object Container, string Key) b) => ReferenceEquals(a.Container, b.Container) && a.Key == b.Key;
        public int GetHashCode((object Container, string Key) k) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Container), k.Key);
    }

    /// <summary>Puts what the module declares into the pool: the next declaring takes these symbols again where the same name is declared.</summary>
    internal void KeepSymbolsOf(ModuleSymbol module)
    {
        var pool = _pool ??= new Dictionary<(object, string), object>(new ContainerKey());
        void Harvest(SymbolTable table)
        {
            foreach (var symbol in table.Symbols)
            {
                if (KeyOf(symbol) is { } key) pool.TryAdd((table, key), symbol);
                switch (symbol)
                {
                    case TypeSymbol t when !ReferenceEquals(t.Members, table) && ReferenceEquals(t.Home, module) && t.Declaration is not null:
                        for (var i = 0; i < t.Generics.Length; i++) pool.TryAdd((t, $"g{i}:{t.Generics[i].Name}"), t.Generics[i]);
                        Harvest(t.Members);
                        break;
                    case FunctionSymbol f:
                        for (var i = 0; i < f.Generics.Length; i++) pool.TryAdd((f, $"g{i}:{f.Generics[i].Name}"), f.Generics[i]);
                        break;
                }
            }
        }
        Harvest(module.Members);
        KeepImportsOf(module, removeThem: false);
        // the blocks the module declared, with what they hold, by the text of their target and conformances
        var seen = new Dictionary<string, int>();
        foreach (var block in _comp.Extensions.Blocks.Where(b => ReferenceEquals(b.Module, module)))
        {
            var key = BlockKey(block.Decl, seen);
            pool.TryAdd((module.Members, key), block);
            for (var i = 0; i < block.Generics.Length; i++) pool.TryAdd((block, $"g{i}:{block.Generics[i].Name}"), block.Generics[i]);
            foreach (var member in block.MethodScope.Symbols)
                if (KeyOf(member) is { } memberKey) pool.TryAdd((block.MethodScope, memberKey), member);
            foreach (var method in block.Methods)
                for (var i = 0; i < method.Generics.Length; i++) pool.TryAdd((method, $"g{i}:{method.Generics[i].Name}"), method.Generics[i]);
        }
    }

    /// <summary>Puts the import bindings of the module into the pool, and takes them (and the names an import could not bind) out of its table
    /// when asked: the imports are resolved again and bind the same names to what they bind now.</summary>
    internal void KeepImportsOf(ModuleSymbol module, bool removeThem = true)
    {
        var pool = _pool ??= new Dictionary<(object, string), object>(new ContainerKey());
        var counts = new Dictionary<string, int>();
        foreach (var symbol in module.Members.Symbols)
            if (symbol is ImportBindingSymbol { Declaration: ImportDecl imp } binding && binding.Name != "Self")
                pool.TryAdd((module.Members, ImportKey(binding.Name, imp, counts)), binding);
        if (removeThem) module.Members.Remove(s => s is ExternalSymbol || s is ImportBindingSymbol { Declaration: ImportDecl });
    }

    private static string ImportKey(string name, ImportDecl imp, Dictionary<string, int> counts)
    {
        var prefix = "I:" + name + "@" + Sema.NodeText.Of(imp);
        counts[prefix] = counts.TryGetValue(prefix, out var n) ? n + 1 : 1;
        return prefix + "#" + counts[prefix];
    }

    private readonly Dictionary<(object Container, string Key), int> _importCounts = new(new ContainerKey());

    private ImportBindingSymbol ReuseImport(SymbolTable scope, ImportBindingSymbol made, ImportDecl imp)
    {
        if (_pool is null) return made;
        var prefix = "I:" + made.Name + "@" + Sema.NodeText.Of(imp);
        var n = _importCounts.TryGetValue((scope, prefix), out var c) ? c + 1 : 1;
        _importCounts[(scope, prefix)] = n;
        if (!_pool.Remove((scope, prefix + "#" + n), out var old) || old is not ImportBindingSymbol taken) return made;
        taken.Target = made.Target;
        taken.Declaration = made.Declaration;
        return taken;
    }

    // where a block stands in the order a whole run writes them: the part of the run it is written in, and the place in it
    private int _blockPhase, _blockSequence;

    /// <summary>The blocks taken again by this run; the module's others are gone from it.</summary>
    private readonly HashSet<ExtensionBlock> _takenBlocks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _blockOrdinals = new();

    private static string BlockKey(ExtendDecl ex, Dictionary<string, int> seen)
    {
        var text = "X:" + Sema.NodeText.Of(ex.Target) + "::" + string.Join(",", ex.Interfaces.Select(Sema.NodeText.Of));
        seen[text] = seen.TryGetValue(text, out var n) ? n + 1 : 1;
        return text + "#" + seen[text];
    }

    /// <summary>Takes the blocks the module declared before and did not declare now out of the registry.</summary>
    private void DropBlocksNotTaken(ModuleSymbol module) => _comp.Extensions.RemoveFromExcept(module, _takenBlocks);

    private static string? KeyOf(Symbol symbol) => symbol switch
    {
        TypeSymbol t when t.Declaration is not null && !ReferenceEquals(t.Members, null) => "T:" + t.Name,
        FunctionSymbol { Declaration: FunctionDecl d } => "F:" + Sema.NodeText.Skeleton(d),
        FieldSymbol => "V:" + symbol.Name,
        GlobalSymbol => "G:" + symbol.Name,
        AssociatedTypeSymbol => "A:" + symbol.Name,
        EnumVariantSymbol => "E:" + symbol.Name,
        GenericParamSymbol { SelfOf: not null } => "Self",
        ImportBindingSymbol { Name: "Self" } => "Self",
        _ => null,
    };

    private T Take<T>(object container, string kind, string name, Func<T> make, Action<T> refresh) where T : Symbol
    {
        if (_pool is not null && _pool.Remove((container, kind + name), out var old) && old is T taken)
        {
            refresh(taken);
            return taken;
        }
        return make();
    }

    private TypeSymbol TakeType(ModuleSymbol module, string name, TypeSymbolKind kind, Visibility vis, Decl decl, GenericParam[] generics, bool withSelf = false)
    {
        TypeSymbol? ts = null;
        if (_pool is not null && _pool.Remove((module.Members, "T:" + name), out var old) && old is TypeSymbol { Kind: not TypeSymbolKind.Builtin } taken
            && (taken.SelfParam is not null) == withSelf)
        {
            taken.Members.Clear();
            taken.Kind = kind;
            taken.Visibility = vis;
            taken.Declaration = decl;
            ts = taken;
        }
        if (ts is null)
        {
            var scope = new SymbolTable(module.Members);
            ts = withSelf
                ? new TypeSymbol(name, kind, vis, scope, decl) { SelfParam = new GenericParamSymbol("Self", [], decl) }
                : new TypeSymbol(name, kind, vis, scope, decl);
        }
        ts.Generics = MakeGenerics(ts, generics);
        return ts;
    }

    private ImportBindingSymbol TakeSelf(SymbolTable scope, TypeSymbol ts, Node decl) =>
        Take(scope, "Self", "", () => new ImportBindingSymbol("Self", ts, decl), old => old.Declaration = decl);

    private FieldSymbol TakeField(SymbolTable scope, FieldDecl f) =>
        Take(scope, "V:", f.Name, () => new FieldSymbol(f.Name, f, Vis(f.Visibility)), old => { old.Declaration = f; old.Visibility = Vis(f.Visibility); });

    private GlobalSymbol TakeGlobal(SymbolTable scope, string name, Visibility vis, Node decl) =>
        Take(scope, "G:", name, () => new GlobalSymbol(name, vis, decl), old => { old.Declaration = decl; old.Visibility = vis; });

    private AssociatedTypeSymbol TakeAssociated(SymbolTable scope, AssociatedTypeDecl t, TypeSymbol? owner) =>
        Take(scope, "A:", t.Name, () => new AssociatedTypeSymbol(t.Name, t) { Owner = owner }, old => old.Refill(t, owner));

    private EnumVariantSymbol TakeVariant(SymbolTable scope, EnumVariant v) =>
        Take(scope, "E:", v.Name, () => new EnumVariantSymbol(v.Name, v), old => old.Refill(v));

    // Type parameters go into the member and signature scope so `T` resolves. A collision with a
    // member name is reported by TryDeclare later; a repeated parameter in the list itself is
    // reported here.
    private void DeclareGenerics(SymbolTable scope, GenericParamSymbol[] generics)
    {
        foreach (var g in generics)
            if (!scope.TryDeclare(g))
                _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, ((GenericParam)g.Declaration!).NameSpan,
                    $"'{g.Name}' is already declared in this type parameter list")
                {
                    Labels = PreviousDeclarationLabels(scope, g.Name),
                });
    }

    private void DeclareTop(ModuleSymbol module, Symbol sym, Node decl)
    {
        sym.Home = module;
        // A builtin type's name is no declaration's: 'struct int' would
        // make 'int' mean two things, one of them the language's own.
        if (_comp.Builtins.LookupLocal(sym.Name) is TypeSymbol)
        {
            _de.Report("LYR-RES0011", Severity.Error, NameSpanOf(decl),
                $"'{sym.Name}' is a builtin type — no declaration takes its name");
            return;
        }
        if (!module.Members.TryDeclare(sym))
            _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, NameSpanOf(decl),
                $"'{sym.Name}' is already declared in this module{OverloadHint(module.Members, sym)}")
            {
                Labels = PreviousDeclarationLabels(module.Members, sym.Name),
            });
    }

    private void DeclareMember(ModuleSymbol module, SymbolTable scope, Symbol sym, Node decl)
    {
        sym.Home = module;
        if (!scope.TryDeclare(sym))
            _de.Report(new Diagnostic("LYR-RES0001", Severity.Error, NameSpanOf(decl),
                $"'{sym.Name}' is already declared in this type{OverloadHint(scope, sym)}")
            {
                Labels = PreviousDeclarationLabels(scope, sym.Name),
            });
    }

    /// <summary>
    /// A name collision that involves a FUNCTION is worth a word, because since 3.1 two functions
    /// of one name are legal — they are told apart by their parameter lists — and the collision is
    /// then with something that is not a function at all.
    /// </summary>
    private static string OverloadHint(SymbolTable scope, Symbol sym) =>
        sym is FunctionSymbol || scope.LookupLocal(sym.Name) is FunctionSymbol
            ? " — only two FUNCTIONS may share a name, told apart by how many arguments they take"
            : "";

    // --- Pass 2: Imports ---

    private readonly HashSet<ModuleSymbol> _importsResolved = new(ReferenceEqualityComparer.Instance);

    /// <summary>Binds a module's imports, once. A selective import asks for its target's first —
    /// the names a <c>pub import</c> passes on are members only once they are bound.
    /// A module marks itself before its imports, so a cycle stops here; it is reported as one
    /// (LYR-RES0005).</summary>
    private void ResolveImports(ModuleSymbol module)
    {
        if (_comp.IsCached(module) || !_importsResolved.Add(module)) return;
        foreach (var decl in _comp.AstOf(module).Declarations)
            if (decl is ImportDecl imp)
                _importBinder.Resolve(module, imp, module.Members);
    }

    /// <summary>Binds a block-scoped <c>import</c> statement into <paramref name="blockScope"/>,
    /// reporting each bound <see cref="ImportBindingSymbol"/> through <paramref name="onBinding"/>.</summary>
    public static void ResolveLocalImport(
        Compilation comp, SourceManager sm, DiagnosticEngine de,
        ModuleSymbol module, ImportDecl imp, SymbolTable blockScope,
        Action<ImportBindingSymbol>? onBinding = null)
    {
        new ImportBinder(comp, sm, de, ensureResolved: null, onBinding: onBinding, isLocalScope: true)
            .Resolve(module, imp, blockScope);
    }

    private sealed class ImportBinder(
        Compilation comp, SourceManager sm, DiagnosticEngine de,
        Action<ModuleSymbol>? ensureResolved, Action<ImportBindingSymbol>? onBinding, bool isLocalScope,
        Func<SymbolTable, ImportBindingSymbol, ImportDecl, ImportBindingSymbol>? reuse = null)
    {
        private readonly HashSet<(ImportDecl, string)> _importedAgain = new();

        public void Resolve(ModuleSymbol module, ImportDecl imp, SymbolTable scope)
        {
            if (!comp.TryResolveImportPath(module, imp.Path, out var basePath))
            {
                de.Report("LYR-RES0003", Severity.Error, imp.Span,
                    $"cannot find module '{string.Join('.', imp.Path)}'",
                    DiagnosticNote.Help("a leading 'self' in an import names the current package root, which requires a package"));
                BindUnresolved(module, imp, scope, imp.Path);
                return;
            }

            var checkedDeps = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);
            switch (imp.Clause)
            {
                case null: // import a.b; binds 'b' to the module
                {
                    var target = comp.FindModule(basePath);
                    if (target is null) ReportMissingModule(basePath, imp.Path, imp.Span);
                    else CheckPackageDependency(module, target, imp.Span, checkedDeps);
                    var name = basePath[^1];
                    DeclareImport(module, scope, target is not null
                        ? new ImportBindingSymbol(name, target, imp)
                        : new ExternalSymbol(name, basePath, imp), imp);
                    break;
                }
                case ImportAlias alias: // import a.b as C;
                {
                    var target = comp.FindModule(basePath);
                    if (target is null) ReportMissingModule(basePath, imp.Path, imp.Span);
                    else CheckPackageDependency(module, target, imp.Span, checkedDeps);
                    DeclareImport(module, scope, target is not null
                        ? new ImportBindingSymbol(alias.Alias, target, imp)
                        : new ExternalSymbol(alias.Alias, basePath, imp), imp);
                    break;
                }
                case ImportSelective sel: // import a.b { x, y as z, d { E }, self };
                    ResolveGroup(module, scope, imp, basePath, imp.Path, sel.EffectiveItems(), isTopFlat: sel.Items.All(i => i is ImportLeaf { Path.Length: 1 }), checkedDeps);
                    break;
            }
        }

        private void BindUnresolved(ModuleSymbol module, ImportDecl imp, SymbolTable scope, string[] basePath)
        {
            switch (imp.Clause)
            {
                case null:
                    DeclareImport(module, scope, new ExternalSymbol(basePath[^1], basePath, imp), imp);
                    break;
                case ImportAlias alias:
                    DeclareImport(module, scope, new ExternalSymbol(alias.Alias, basePath, imp), imp);
                    break;
                case ImportSelective sel:
                    BindGroup(basePath, sel.EffectiveItems());
                    break;
            }

            void BindGroup(string[] prefix, IReadOnlyList<ImportNode> items)
            {
                foreach (var item in items)
                {
                    switch (item)
                    {
                        case ImportSubgroup sub:
                            BindGroup([.. prefix, .. sub.Path], sub.Items);
                            break;
                        case ImportLeaf leaf:
                        {
                            var path = leaf.IsSelf ? prefix : [.. prefix, .. leaf.Path];
                            var bound = leaf.BoundName(prefix);
                            var at = leaf.AliasSpan.File.IsValid ? leaf.AliasSpan : leaf.NameSpan;
                            DeclareImport(module, scope, new ExternalSymbol(bound, path, imp), imp, at);
                            break;
                        }
                    }
                }
            }
        }

        private void ResolveGroup(ModuleSymbol module, SymbolTable scope, ImportDecl imp, string[] prefix, string[] writtenPrefix,
            IReadOnlyList<ImportNode> items, bool isTopFlat, HashSet<ModuleSymbol> checkedDeps)
        {
            var prefixModule = comp.FindModule(prefix);
            if (prefixModule is not null)
            {
                ensureResolved?.Invoke(prefixModule);
                CheckPackageDependency(module, prefixModule, imp.Span, checkedDeps);
            }

            var reportedMissingPrefix = false;
            foreach (var item in items)
            {
                switch (item)
                {
                    case ImportSubgroup sub:
                        ResolveGroup(module, scope, imp, [.. prefix, .. sub.Path], [.. writtenPrefix, .. sub.Path],
                            sub.Items, isTopFlat: false, checkedDeps);
                        break;
                    case ImportLeaf leaf when leaf.IsSelf:
                    {
                        var boundName = leaf.BoundName(prefix);
                        var bindSpan = leaf.AliasSpan.File.IsValid ? leaf.AliasSpan : leaf.NameSpan;
                        if (prefixModule is null)
                        {
                            if (!reportedMissingPrefix)
                            {
                                ReportMissingModule(prefix, writtenPrefix, leaf.Span);
                                reportedMissingPrefix = true;
                            }
                            DeclareImport(module, scope, new ExternalSymbol(boundName, prefix, imp), imp, bindSpan);
                        }
                        else
                        {
                            DeclareImport(module, scope, new ImportBindingSymbol(boundName, prefixModule, imp), imp, bindSpan);
                        }
                        break;
                    }
                    case ImportLeaf leaf:
                    {
                        var parentPath = leaf.Path.Length == 1 ? prefix : [.. prefix, .. leaf.Path[..^1]];
                        var writtenParentPath = leaf.Path.Length == 1 ? writtenPrefix : [.. writtenPrefix, .. leaf.Path[..^1]];
                        var parentMod = leaf.Path.Length == 1 ? prefixModule : comp.FindModule(parentPath);
                        if (parentMod is not null && !ReferenceEquals(parentMod, prefixModule))
                            ensureResolved?.Invoke(parentMod);

                        var memberName = leaf.Path[^1];
                        var boundName = leaf.BoundName(prefix);
                        var subPath = (string[])[.. parentPath, memberName];
                        var writtenSubPath = (string[])[.. writtenParentPath, memberName];
                        var subMod = comp.FindModule(subPath);
                        var found = parentMod?.Members.LookupLocal(memberName);

                        if (subMod is not null && (found is null || found is ImportBindingSymbol { Target: ModuleSymbol reexp } && reexp.Path.SequenceEqual(subPath)))
                        {
                            CheckPackageDependency(module, subMod, leaf.Span, checkedDeps);
                            var bindSpan = leaf.AliasSpan.File.IsValid ? leaf.AliasSpan : leaf.NameSpan;
                            DeclareImport(module, scope, new ImportBindingSymbol(boundName, subMod, imp), imp, bindSpan);
                        }
                        else if (parentMod is not null)
                        {
                            CheckPackageDependency(module, parentMod, leaf.Span, checkedDeps);
                            foreach (var imported in ResolveSelective(module, memberName, boundName, leaf.NameSpan, parentMod, imp))
                                DeclareImport(module, scope, imported, imp, leaf.NameSpan);
                        }
                        else
                        {
                            string[] externalPath;
                            if (IsNamespacePrefix(parentPath) || leaf.Path.Length > 1)
                            {
                                externalPath = subPath;
                                ReportMissingModule(subPath, writtenSubPath, leaf.Span);
                            }
                            else
                            {
                                externalPath = parentPath;
                                if (!reportedMissingPrefix)
                                {
                                    ReportMissingModule(parentPath, writtenParentPath, isTopFlat ? imp.Span : leaf.Span);
                                    reportedMissingPrefix = true;
                                }
                            }
                            DeclareImport(module, scope, new ExternalSymbol(boundName, externalPath, imp), imp, leaf.NameSpan);
                        }
                        break;
                    }
                }
            }
        }

        private bool IsNamespacePrefix(string[] path) =>
            comp.Modules.Any(m => m.Path.Length > path.Length && m.Path.Take(path.Length).SequenceEqual(path, StringComparer.Ordinal))
            || (path.Length == 1 && comp.KnownPackages?.Contains(path[0]) == true);

        private void ReportMissingModule(string[] resolvedPath, string[] writtenPath, Span at)
        {
            // 'geo.lib' is what the root module's file looks like and what it is not called.
            if (resolvedPath is [var package, Compilation.RootModuleFile])
            {
                var hint = writtenPath[0] == "self" ? $"import 'self' or '{package}'" : $"import '{package}'";
                de.Report("LYR-RES0003", Severity.Error, at,
                    $"cannot find module '{string.Join('.', resolvedPath)}'",
                    DiagnosticNote.Help($"a package's 'src/{Compilation.RootModuleFile}.lyr' is the module "
                        + $"'{package}' itself — {hint}"));
                return;
            }

            // A module path a typo away from one there is: the path changed, for a reader to take.
            var candidate = string.Join('.', resolvedPath);
            var written = string.Join('.', writtenPath);
            var text = sm.GetText(at.File);
            var foundAt = text.IndexOf(written, at.Start, at.End - at.Start, StringComparison.Ordinal);
            var near = Lyric.Sema.NameSuggestion.For(candidate, comp.Modules.Where(m => m.Path.Length > 0).Select(m => m.FullName));
            if (near is not null && writtenPath[0] == "self" && near.StartsWith(resolvedPath[0] + ".", StringComparison.Ordinal))
                near = "self." + near[(resolvedPath[0].Length + 1)..];
            if (near is not null && foundAt >= 0)
                de.Report("LYR-RES0003", Severity.Error, at, $"cannot find module '{candidate}'",
                    DiagnosticNote.Suggest($"did you mean '{near}'?",
                        new Replacement(new Span(at.File, foundAt, foundAt + written.Length), near, Applicability.NeedsReview)));
            else
                de.Report("LYR-RES0003", Severity.Error, at, $"cannot find module '{candidate}'");
        }

        private void CheckPackageDependency(ModuleSymbol from, ModuleSymbol target, Span at, HashSet<ModuleSymbol> checkedDeps)
        {
            if (comp.PackageDependencies is not { } declared || !checkedDeps.Add(target)) return;
            var pkgFrom = Compilation.PackageOf(from);
            var pkgTo = Compilation.PackageOf(target);
            if (pkgFrom != pkgTo && pkgTo != "std" && !(declared.TryGetValue(pkgFrom, out var own) && own.Contains(pkgTo)))
                de.Report("LYR-RES0014", Severity.Error, at,
                    $"package '{pkgTo}' is no dependency of '{pkgFrom}' — a package imports what its lyric.toml declares");
        }

        private IReadOnlyList<Symbol> ResolveSelective(ModuleSymbol module, string name, string bound, Span at,
            ModuleSymbol? target, ImportDecl imp)
        {
            if (target is null) return [new ExternalSymbol(bound, imp.Path, imp)];

            var found = target.Members.LookupLocal(name);
            if (found is null)
            {
                if (!de.IsUnparsed(new Span(comp.AstOf(target).Span.File, 0, 0)))
                {
                    var near = Lyric.Sema.NameSuggestion.Note(
                        name,
                        target.Members.Symbols.Where(s => comp.Visible(s, module)).Select(s => s.Name),
                        at);
                    de.Report("LYR-RES0004", Severity.Error, at,
                        $"module '{target.FullName}' has no exported '{name}'",
                        near is { } n ? [n] : []);
                }
                return [new ErrorSymbol(name)];
            }

            if (found is ImportBindingSymbol or ExternalSymbol && !comp.Visible(found, module))
            {
                de.Report(new Diagnostic("LYR-RES0009", Severity.Error, at, comp.Hidden(found))
                {
                    Labels = Compilation.HiddenLabel(found) is { } hl ? [hl] : null,
                });
                return [new ErrorSymbol(name)];
            }

            var set = target.Members.OverloadsLocal(name);
            var visible = set.Where(f => comp.Visible(f, module)).ToArray();
            if (visible.Length > 0 && visible.Length < set.Count)
                return visible.Select(Symbol (fn) => new ImportBindingSymbol(bound, fn, imp)).ToArray();
            if (visible.Length == 0 && !comp.Visible(found, module))
                de.Report(new Diagnostic("LYR-RES0009", Severity.Error, at, comp.Hidden(found))
                {
                    Labels = Compilation.HiddenLabel(found) is { } hl ? [hl] : null,
                });
            else if (imp.IsPublic && !comp.Exported(found))
                de.Report(new Diagnostic("LYR-RES0010", Severity.Error, at,
                    $"'{name}' is not pub, and 'pub import' passes on what is pub — mark it 'pub' where it is declared")
                {
                    Labels = Compilation.HiddenLabel(found) is { } hl ? [hl] : null,
                });

            var overloads = target.Members.OverloadsLocal(name);
            if (overloads.Count < 2)
                return [new ImportBindingSymbol(bound, PassedOn(found), imp)];

            return overloads.Select(Symbol (fn) => new ImportBindingSymbol(bound, fn, imp)).ToArray();
        }

        private static Symbol PassedOn(Symbol symbol)
        {
            while (symbol is ImportBindingSymbol { Reexported: true } binding) symbol = binding.Target;
            return symbol;
        }

        private void DeclareImport(ModuleSymbol module, SymbolTable scope, Symbol sym, ImportDecl imp, Span? at = null)
        {
            if (sym is ImportBindingSymbol made && reuse is not null) sym = reuse(scope, made, imp);
            sym.Home = module;
            if (sym is ImportBindingSymbol binding)
            {
                binding.Reexported = imp.IsPublic;
                onBinding?.Invoke(binding);
            }
            if (sym is ImportBindingSymbol { Target: FunctionSymbol again }
                && scope.OverloadsLocal(sym.Name).Any(f => ReferenceEquals(f, again)))
            {
                if (_importedAgain.Add((imp, sym.Name)))
                    de.Report(new Diagnostic("LYR-RES0001", Severity.Error, at ?? imp.Span,
                        $"'{sym.Name}' is already imported here — an import is written once")
                    {
                        Labels = PreviousDeclarationLabels(scope, sym.Name),
                    });
                return;
            }
            if (!scope.TryDeclare(sym))
                de.Report(new Diagnostic("LYR-RES0001", Severity.Error, at ?? NameSpanOf(imp),
                    $"'{sym.Name}' is already declared in this {(isLocalScope ? "scope" : "module")}")
                {
                    Labels = PreviousDeclarationLabels(scope, sym.Name),
                });
        }
    }

    /// <summary>
    /// One namespace per module: a name a module declares or imports
    /// is not also the last segment of one of its submodules — 'app.net.http' would otherwise mean
    /// the module and the member, and which one depended on the route. Asked of the modules the
    /// program loads and of the files of its packages (<see cref="Compilation.ModuleOnDisk"/>):
    /// a submodule nobody imported here is one all the same — for the root module too, whose
    /// names stand beside every module of its package.
    ///
    /// <para>An import that binds a module under its own last segment — <c>pub import
    /// geo.shapes;</c> in <c>geo</c> — is that module: the name has one meaning, and a root
    /// module that passes its submodules on is the facade it is meant to be.</para>
    /// </summary>
    private void CheckOneNamespace(IReadOnlySet<ModuleSymbol>? only)
    {
        foreach (var module in _comp.Modules)
        {
            if (_comp.IsCached(module) || (only is not null && !only.Contains(module))) continue;
            foreach (var symbol in module.Members.Symbols)
            {
                string[] path = [.. module.Path, symbol.Name];
                if (_comp.FindModule(path) is null && _comp.ModuleOnDisk?.Invoke(path) != true) continue;
                if (symbol.Declaration is not { } declaration) continue;
                if (symbol is ImportBindingSymbol { Target: ModuleSymbol itself } && itself.Path.SequenceEqual(path)) continue;
                _de.Report("LYR-RES0012", Severity.Error, NameSpanOf(declaration),
                    $"'{symbol.Name}' in module '{module.FullName}' is also the module '{string.Join('.', path)}' — "
                    + "one name has one meaning in a module");
            }
        }
    }

    private void DetectImportCycles(IReadOnlySet<ModuleSymbol>? only)
    {
        var idx = new Dictionary<ModuleSymbol, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _comp.Modules.Count; i++) idx[_comp.Modules[i]] = i;
        var state = new int[_comp.Modules.Count]; // 0 = neu, 1 = im Stack, 2 = fertig
        var stack = new List<ModuleSymbol>();

        void Dfs(ModuleSymbol m)
        {
            if (_comp.IsCached(m)) { state[idx[m]] = 2; return; }
            state[idx[m]] = 1;
            stack.Add(m);
            foreach (var imp in Compilation.AllImports(_comp.AstOf(m)))
            {
                foreach (var t in _comp.ImportedModules(m, imp))
                {
                    if (state[idx[t]] == 1)
                    {
                        var start = stack.IndexOf(t);
                        var cycle = start >= 0
                            ? string.Join(" -> ", stack.Skip(start).Append(t).Select(x => x.FullName))
                            : $"{m.FullName} -> {t.FullName}";
                        _de.Report("LYR-RES0005", Severity.Error, imp.Span,
                            $"import cycle involving module '{t.FullName}': {cycle}");
                    }
                    else if (state[idx[t]] == 0) Dfs(t);
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[idx[m]] = 2;
        }

        // a cycle that an edit makes runs through a module the edit gave new imports
        for (var i = 0; i < _comp.Modules.Count; i++)
            if (state[i] == 0 && !_comp.IsCached(_comp.Modules[i]) && (only is null || only.Contains(_comp.Modules[i]))) Dfs(_comp.Modules[i]);
    }

    // --- pass 3: binding type names ---

    private void BindTypeNames(ModuleSymbol module)
    {
        _module = module;
        var scope = module.Members;
        foreach (var decl in _comp.AstOf(module).Declarations) BindDeclTypes(decl, scope);
        foreach (var item in _synthesizedConformanceNodes)
        {
            if (!ReferenceEquals(item.Module, module)) continue;
            var ownerScope = MemberScope(scope, item.OwnerName);
            BindSynthesizedInterfaceNode(item.Node, ownerScope);
            _binding.RecordSynthesizedInterface(item.Node.Span.File, item.Node, module);
        }
    }

    private void BindSynthesizedInterfaceNode(TypeNode type, SymbolTable scope)
    {
        if (type is not NamedType n) return;
        if (ResolveTypePath(n, scope) is { } sym)
            _binding.Bind(n, sym);
        foreach (var a in n.TypeArguments) BindSynthesizedInterfaceNode(a, scope);
    }

    private void BindDeclTypes(Decl decl, SymbolTable scope)
    {
        switch (decl)
        {
            case FunctionDecl fn: BindFunctionTypes(fn, scope); break;
            case StructDecl s: { var ms = MemberScope(scope, s.Name); BindGenerics(s.Generics, ms); BindEach(s.Interfaces, ms); BindMembers(s.Members, ms); break; }
            case ClassDecl c: { var ms = MemberScope(scope, c.Name); BindGenerics(c.Generics, ms); BindEach(c.Interfaces, ms); BindMembers(c.Members, ms); break; }
            case EnumDecl e:
                var es = MemberScope(scope, e.Name);
                BindGenerics(e.Generics, es);
                BindEach(e.Interfaces, es);
                foreach (var v in e.Variants)
                {
                    foreach (var t in v.TupleFields ?? []) BindType(t, es);
                    foreach (var f in v.StructFields ?? []) BindType(f.Type, es);
                }
                foreach (var m in e.Methods) BindFunctionTypes(m, es);
                foreach (var t in e.Types) BindAssociatedType(t, es);
                break;
            case InterfaceDecl i:
                var isc = MemberScope(scope, i.Name);
                BindGenerics(i.Generics, isc);
                BindEach(i.Interfaces, isc);
                foreach (var m in i.Members) BindFunctionTypes(m, isc);
                foreach (var t in i.Types) BindAssociatedType(t, isc);
                break;
            // ExtendDecl goes to ResolveExtensionTargets, which needs the block method scope for
            // generics.
            case TypeAliasDecl a:
                var asc = MemberScope(scope, a.Name);
                BindGenerics(a.Generics, asc);
                BindType(a.Aliased, asc);
                break;
            case GlobalBindingDecl g:
                if (g.Binding.Type is not null) BindType(g.Binding.Type, scope);
                break;
        }
    }

    // Pass 3.5: bind extend targets and signatures. Runs after every BindTypeNames, so each target
    // type is known. Signatures bind against the block method scope (parent = module) plus the
    // method generics, so `T` in `fn map<T>(x: T)` resolves.
    private void ResolveExtensionTargets(IReadOnlySet<ModuleSymbol>? only)
    {
        for (var i = _comp.CachedExtensionCount; i < _comp.Extensions.Blocks.Count; i++)
        {
            var block = _comp.Extensions.Blocks[i];
            if (only is not null && !only.Contains(block.Module)) continue;
            _module = block.Module;
            var scope = block.MethodScope;
            BindGenerics(block.Decl.Generics, scope);
            BindType(block.Decl.Target, scope);

            var sym = _binding.Resolve(block.Decl.Target);
            if (sym is ImportBindingSymbol ib) sym = ib.Target;
            // A named target, plain or an instance ('List<T>', 'Box<int>'); an array,
            // an optional, a tuple or a function type has no symbol and leaves Target null — the
            // constructor target below says what it is.
            block.Target = block.Decl.Target is NamedType ? sym as TypeSymbol : null;
            // 'extend<T> T[]', 'extend<T> ?T', a tuple, a function type (spec 05 §13 rule 6):
            // a shape, no symbol.
            block.IsConstructorTarget = block.Decl.Target is ArrayType or NullableType or AST.TupleType or AST.FunctionType;
            // 'extend<T :: [I]> T': the target is the block's own parameter — a blanket
            // block, which every type its constraints admit receives.
            block.IsBlanketTarget = block.Decl.Target is NamedType { TypeArguments.Length: 0 }
                && sym is GenericParamSymbol blanket && block.Generics.Contains(blanket);
            // 'Self' in the block is the target, known before the signatures bind — for a
            // plain target; an instance target is written out.
            if (block.Target is { } target && block.Decl.Target is NamedType { TypeArguments.Length: 0 })
                scope.TryDeclare(new ImportBindingSymbol("Self", target, block.Decl));

            BindEach(block.Decl.Interfaces, scope);
            foreach (var m in block.Decl.Methods) BindFunctionTypes(m, scope);
            foreach (var t in block.Decl.Types) if (t.Type is not null) BindType(t.Type, scope);
        }
    }

    private void BindMembers(Decl[] members, SymbolTable scope)
    {
        foreach (var m in members)
        {
            if (m is FieldDecl f) BindType(f.Type, scope);
            else if (m is FunctionDecl fn) BindFunctionTypes(fn, scope);
            else if (m is AssociatedTypeDecl t) BindAssociatedType(t, scope);
        }
    }

    /// <summary>An associated type's bound and its default or answer.</summary>
    private void BindAssociatedType(AssociatedTypeDecl t, SymbolTable scope)
    {
        foreach (var b in t.Bounds) BindType(b, scope);
        if (t.Type is not null) BindType(t.Type, scope);
    }

    private void BindFunctionTypes(FunctionDecl fn, SymbolTable scope)
    {
        // A generic function binds its signature against a scope holding the type parameters — the
        // same symbol instances that sit on the FunctionSymbol, so the sema sees them as identical.
        var fsym = scope.FunctionFor(fn.Name, fn);
        var sig = fsym is { Generics.Length: > 0 } ? WithGenerics(scope, fsym.Generics) : scope;
        foreach (var p in fn.Parameters) BindType(p.Type, sig);
        if (fn.ReturnType is not null) BindType(fn.ReturnType, sig);
        foreach (var thrown in fn.Throws?.Types ?? []) BindType(thrown, sig);
        foreach (var g in fn.Generics)
            foreach (var c in g.Constraints)
                BindType(c, sig);
        CheckBounds(fn.Generics);
        // Body types, meaning local bindings and casts, are handled by the sema.
    }

    private static SymbolTable MemberScope(SymbolTable enclosing, string typeName) =>
        (enclosing.LookupLocal(typeName) as TypeSymbol)?.Members ?? enclosing;

    private SymbolTable WithGenerics(SymbolTable parent, GenericParamSymbol[] generics)
    {
        var s = new SymbolTable(parent);
        DeclareGenerics(s, generics);
        return s;
    }

    private void BindEach(TypeNode[] types, SymbolTable scope)
    {
        foreach (var t in types) BindType(t, scope);
    }

    private void BindGenerics(GenericParam[] generics, SymbolTable scope)
    {
        foreach (var g in generics)
        {
            foreach (var c in g.Constraints)
                BindType(c, scope);
            // A default type argument binds in the declaration's scope, where 'Self' and
            // the earlier parameters are.
            if (g.Default is not null) BindType(g.Default, scope);
        }
        CheckBounds(generics);
    }

    /// <summary>A type parameter's bounds, once bound: each names an interface, and each is written
    /// once (<c>LYR-SEM0078</c>, as in a conformance list). A name that did not resolve was
    /// reported already.</summary>
    private void CheckBounds(GenericParam[] generics)
    {
        foreach (var g in generics)
        {
            var seen = new List<(string Key, Span Span)>();
            foreach (var c in g.Constraints)
            {
                var named = c is NamedType nt ? _binding.Resolve(nt) : null;
                if (named is ImportBindingSymbol imported) named = imported.Target;
                if (named is ErrorSymbol) continue;
                if (named is not TypeSymbol { Kind: TypeSymbolKind.Interface })
                {
                    var what = named is not null ? $"'{named.Name}' is not one" : "this type is not one";
                    _de.Report("LYR-SEM0078", Severity.Error, c.Span,
                        $"only an interface can bound the type parameter '{g.Name}' — {what}");
                    continue;
                }
                if (BoundKey(c) is not { } key) continue;
                var first = seen.FindIndex(s => s.Key == key);
                if (first >= 0)
                {
                    _de.Report("LYR-SEM0078", Severity.Error, c.Span,
                        $"'{string.Join('.', ((NamedType)c).Path)}' repeats an earlier bound of '{g.Name}' — one bound, written once",
                        new DiagnosticNote(seen[first].Span, "the first bound is here"));
                    continue;
                }
                seen.Add((key, c.Span));
            }
        }
    }

    /// <summary>A bound as the symbols it names, for the repetition test: two spellings of one
    /// interface at the same arguments are one key. <c>null</c> where a part is no named type.</summary>
    private string? BoundKey(TypeNode node)
    {
        if (node is not NamedType nt) return null;
        var s = _binding.Resolve(nt);
        if (s is ImportBindingSymbol imported) s = imported.Target;
        if (s is null) return null;
        var head = s is TypeSymbol ts ? $"{ts.Name}#{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(ts)}" : string.Join('.', nt.Path);
        if (nt.TypeArguments.Length == 0) return head;
        var args = new List<string>();
        for (var i = 0; i < nt.TypeArguments.Length; i++)
        {
            if (BoundKey(nt.TypeArguments[i]) is not { } a) return null;
            var label = nt.ArgumentNames?[i];
            args.Add(label is null ? a : $"{label} = {a}");
        }
        return $"{head}<{string.Join(", ", args)}>";
    }

    private static Symbol? ValueNamed(string[] path, SymbolTable scope)
    {
        var symbol = scope.Lookup(path[0]);
        for (var i = 0; ; i++)
        {
            if (symbol is ImportBindingSymbol import) symbol = import.Target;
            if (i == path.Length - 1) return symbol is GlobalSymbol ? symbol : null;
            symbol = symbol switch
            {
                ModuleSymbol module => module.Members.LookupLocal(path[i + 1]),
                TypeSymbol type => type.Members.LookupLocal(path[i + 1]),
                _ => null,
            };
        }
    }

    private void BindType(TypeNode type, SymbolTable scope)
    {
        switch (type)
        {
            case NamedType n:
                var sym = ResolveTypePath(n, scope);
                // 'Vec<wide>': an argument may name a value; whether it is a constant is the checker's
                if (sym is null && n is { IsArgument: true, TypeArguments.Length: 0 } && ValueNamed(n.Path, scope) is { } value)
                    _binding.Bind(n, value);
                else if (sym is null)
                {
                    var nameAt = n.NameSpan.File.IsValid ? n.NameSpan : n.Span;
                    var near = TypeSuggestion(n, scope, nameAt);
                    _de.Report("LYR-RES0002", Severity.Error, nameAt,
                        $"unresolved type '{string.Join('.', n.Path)}'",
                        near is { } suggestion ? [suggestion] : []);
                    _binding.Bind(n, new ErrorSymbol(n.Path[^1]));
                }
                else _binding.Bind(n, sym);
                foreach (var a in n.TypeArguments) BindType(a, scope);
                break;
            case NullableType nn: BindType(nn.Inner, scope); break;
            case ThrowingType th:
                BindType(th.Inner, scope);
                foreach (var t in th.Thrown) BindType(t, scope);
                break;
            case FieldTypeByInfo byInfo: BindType(byInfo.Owner, scope); break; // the field is the round's
            case ArrayType a:
                BindType(a.Element, scope);
                // 'T[N]' of a value parameter: known before any type of the signature is read
                if (a.LengthName is { Path: [var length] } && scope.Lookup(length) is GenericParamSymbol { ValueType: not null } parameter)
                {
                    parameter.UsedAsLength = true;
                    _binding.Bind(a, parameter);
                }
                break;
            case TupleType t: foreach (var e in t.Elements) BindType(e, scope); break;
            case FunctionType f:
                foreach (var p in f.Parameters) BindType(p, scope);
                BindType(f.ReturnType, scope);
                foreach (var thrown in f.Throws?.Types ?? []) BindType(thrown, scope);
                break;
            case ErrorType: break;
        }
    }

    private Symbol? ResolveTypePath(NamedType node, SymbolTable scope)
    {
        // a type name a 'quote' wrote is the macro's module's
        if (node.QuotedFrom is { } quoted && _comp.FindModule(quoted.Split('.')) is { } quotedHome) scope = quotedHome.Members;
        var path = node.Path;
        var file = node.Span.File;
        var head = scope.Lookup(path[0]);
        // 'T.Item', 'Self.Item', 'P.Item': the second segment names an associated type,
        // which the sema reads off the head, and a further one an associated type of that
        // ('A.Iter.Item', 05 §8 rule 4); the node is bound to the head.
        if (path.Length >= 2 && (head is GenericParamSymbol or TypeSymbol or ImportBindingSymbol { Target: TypeSymbol }))
            return head;
        if (head is null) return BuiltinType(path[0], file);
        if (path.Length == 1)
        {
            if (IsTypeLike(head)) return head;
            // A value of the name in the way (a variant, a function, a global) is no type, and a
            // type position looks past it as it looks past a module (BuiltinType): in
            // 'enum Expr { Literal(Literal, Span) }' the payload names the TYPE Literal of the
            // module, not the enum's own variant, which stands nearer (std.syntax).
            return scope.Lookup(path[0], IsTypeLike) ?? BuiltinType(path[0], file);
        }

        // Multi-segment paths navigate through imported modules only.
        for (var i = 1; i < path.Length; i++)
        {
            switch (head)
            {
                case ExternalSymbol: return head; // everything behind an external module is external
                case ImportBindingSymbol { Target: ModuleSymbol mod } qualifier:
                    var next = mod.Members.LookupLocal(path[i]);
                    if (next is null) return null;
                    // A type named through a module is visible from here, or reported
                    // — and bound all the same, so its uses fail no second time.
                    if (_module is { } from && !_comp.Visible(next, from))
                        _de.Report(new Diagnostic("LYR-RES0009", Severity.Error, node.NameSpan.File.IsValid ? node.NameSpan : node.Span, _comp.Hidden(next))
                        {
                            Labels = Compilation.HiddenLabel(next) is { } hl ? [hl] : null,
                        });
                    // The qualifier is a mention of the import and the only one in this path;
                    // nothing else records it, because it has no node to be bound to.
                    _binding.MarkQualifier(file, qualifier);
                    head = next;
                    break;
                default:
                    return null; // nested types and the like are not provided for
            }
        }
        return IsTypeLike(head) ? head : null;
    }

    private DiagnosticNote? TypeSuggestion(NamedType node, SymbolTable scope, Span nameAt)
    {
        if (node.Path.Length != 1) return null;
        static IEnumerable<string> TypeNamesIn(SymbolTable s)
        {
            for (var table = s; table is not null; table = table.Parent)
                foreach (var symbol in table.Symbols)
                {
                    var target = symbol is ImportBindingSymbol shell ? shell.Target : symbol;
                    if (target is TypeSymbol or GenericParamSymbol or ExternalSymbol)
                        yield return symbol.Name;
                }
        }
        return Lyric.Sema.NameSuggestion.Note(node.Path[0], TypeNamesIn(scope), nameAt);
    }

    /// <summary>
    /// The builtin type of this name, when a TYPE position found something that is not one.
    ///
    /// <para>A MODULE IS NOT A TYPE. <c>import std.string;</c> binds <c>string</c> as a namespace
    /// — legal by the scoping rules, module members shadow the builtin root scope like any parent
    /// — and until now that made the builtin type <c>string</c> unnameable for the rest of the
    /// file: <c>fn f(): string</c> reported <c>LYR-RES0002: unresolved type 'string'</c>. Importing
    /// the module named after a type removed the type.</para>
    ///
    /// <para>The shadowing itself is not the error, and it still warns (<c>LYR-SEM0077</c>) — what
    /// was wrong is giving up in a position where the namespace cannot have been meant. A type
    /// annotation admits types; a module has never been one, so it does not stand in the way of
    /// one. The value position is untouched: <c>string.length(s)</c> still reaches the module.</para>
    ///
    /// <para>The warning was silent as well, and for a reason worth keeping: warnings run only over
    /// a program without errors, because a warning computed from half a table is a guess with a
    /// confident tone. So the one diagnostic that explained the situation was withheld exactly
    /// when the situation bit. Fixing the resolution is what lets it be heard.</para>
    /// </summary>
    private Symbol? BuiltinType(string name, FileId file) =>
        _comp.Builtins.LookupLocal(name) as TypeSymbol ?? ImplicitType(name, file);

    /// <summary>A type named without an import: the prelude's in a program's own code;
    /// std.core's in what the compiler wrote.</summary>
    private TypeSymbol? ImplicitType(string name, FileId file) =>
        !_comp.IsSynthesized(file) ? _comp.PreludeMember(name) as TypeSymbol : CoreType(name);

    /// <summary>A public type of <c>std.core</c>, visible without an import
    /// (<c>Any</c> among them): the last answer for a bare type name, after the scope
    /// and the builtins — a program's own name of the kind wins.</summary>
    private TypeSymbol? CoreType(string name) =>
        _comp.FindModule(["std", "core"])?.Members.LookupLocal(name) is TypeSymbol { Visibility: Visibility.Public } core ? core : null;

    // --- Helpers ---

    /// <summary>The word as a visibility: none means <c>internal</c>.</summary>
    private Visibility Vis(VisibilityWord word) => word switch
    {
        VisibilityWord.Pub => Visibility.Public,
        VisibilityWord.Internal => Visibility.Internal,
        VisibilityWord.Private => Visibility.Private,
        _ => Visibility.Internal,
    };

    private static bool IsPublic(Symbol s) => s switch
    {
        TypeSymbol t => t.Visibility == Visibility.Public,
        FunctionSymbol f => f.Visibility == Visibility.Public,
        GlobalSymbol g => g.Visibility == Visibility.Public,
        _ => true // externals, imports and builtins count as accessible
    };

    private static bool IsTypeLike(Symbol s) => s switch
    {
        TypeSymbol => true,
        GenericParamSymbol => true, // T is an (abstract) type
        ExternalSymbol => true,
        ErrorSymbol => true,
        ImportBindingSymbol ib => IsTypeLike(ib.Target),
        _ => false // functions, globals, fields, variants and modules are not types
    };
}
