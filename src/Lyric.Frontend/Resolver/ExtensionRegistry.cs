using Lyric.AST;
using Lyric.Sema;

namespace Lyric.Resolver;

/// <summary>
/// Registers `extend` blocks. Extension methods are NOT merged into the target type's member
/// table, which could not express import-bound visibility; they are collected here, as in C#'s
/// extension method model. The type checker consults the registry during member lookup and
/// filters by visibility: the declaring module is the current one or imported by it.
/// </summary>
public sealed class ExtensionRegistry
{
    private readonly List<ExtensionBlock> _blocks = new();
    private readonly Dictionary<TypeSymbol, List<ExtensionMethod>> _byTarget = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<ExtensionBlock> Blocks => _blocks;

    public void Add(ExtensionBlock block) => _blocks.Add(block);

    /// <summary>Takes a block back as if never declared: an implicit synthesis (the unasked
    /// <c>Debug</c>) whose body does not check. The index is rebuilt, so no lookup finds it.</summary>
    public void Withdraw(ExtensionBlock block)
    {
        if (_blocks.Remove(block)) _withdrawn.Add(block);
        BuildIndex();
    }

    // the implicit blocks taken back, which a check of their module tries again: what held them back may be gone
    private readonly List<ExtensionBlock> _withdrawn = [];

    /// <summary>Puts the blocks that were taken back for the modules of <paramref name="scope"/> where they stood, to be tried again; the order is the
    /// one <paramref name="key"/> says.</summary>
    internal void Reinstate(IReadOnlySet<ModuleSymbol> scope, int keepFirst, Func<ExtensionBlock, (int Phase, int Module, int Sequence)> key)
    {
        var back = _withdrawn.Where(b => scope.Contains(b.Module)).ToList();
        if (back.Count == 0) return;
        _withdrawn.RemoveAll(b => scope.Contains(b.Module));
        _blocks.AddRange(back);
        Sort(keepFirst, key);
    }

    /// <summary>Puts the blocks after the first <paramref name="keepFirst"/> in the order <paramref name="key"/> says, and builds the index again: the
    /// order a whole run writes them in, which lookups of methods go through.</summary>
    internal void Sort(int keepFirst, Func<ExtensionBlock, (int Phase, int Module, int Sequence)> key)
    {
        var tail = _blocks.Skip(keepFirst).OrderBy(key).ToList();
        _blocks.RemoveRange(keepFirst, _blocks.Count - keepFirst);
        _blocks.AddRange(tail);
        BuildIndex();
    }

    /// <summary>Takes out the blocks of a module that are not in <paramref name="kept"/>, and builds the index again.</summary>
    internal void RemoveFromExcept(ModuleSymbol module, ISet<ExtensionBlock> kept)
    {
        _withdrawn.RemoveAll(b => ReferenceEquals(b.Module, module));
        if (_blocks.RemoveAll(b => ReferenceEquals(b.Module, module) && !kept.Contains(b)) > 0) BuildIndex();
    }

    /// <summary>Takes out the blocks a module declared and builds the index again. A block another module asked the
    /// standard library for (an inline array's) is that library's and stays.</summary>
    public void RemoveFrom(ModuleSymbol module)
    {
        _withdrawn.RemoveAll(b => ReferenceEquals(b.Module, module));
        if (_blocks.RemoveAll(b => ReferenceEquals(b.Module, module)) > 0) BuildIndex();
    }

    /// <summary>Builds the lookup index after target resolution.</summary>
    public void BuildIndex()
    {
        _byTarget.Clear();
        _blockOf.Clear();
        foreach (var b in _blocks)
        {
            foreach (var m in b.Methods) _blockOf[m] = b;
            if (b.Target is null) continue;
            if (!_byTarget.TryGetValue(b.Target, out var list))
                _byTarget[b.Target] = list = new();
            foreach (var m in b.Methods)
                list.Add(new ExtensionMethod(m, b.Module, b));
        }
    }

    /// <summary>All extension methods registered for <paramref name="target"/>
    /// (unfiltered; the caller checks visibility).</summary>
    public IReadOnlyList<ExtensionMethod> MethodsFor(TypeSymbol target) =>
        _byTarget.TryGetValue(target, out var list) ? list : [];

    private readonly Dictionary<Symbol, ExtensionBlock> _blockOf = new(ReferenceEqualityComparer.Instance);

    /// <summary>The block a method was declared in.</summary>
    public ExtensionBlock? BlockOf(Symbol method) => _blockOf.TryGetValue(method, out var block) ? block : null;
}

/// <summary>An `extend` block with its method symbols and its declaring module.
/// <see cref="Target"/> is set in pass 3 (null when unresolvable).</summary>
public sealed class ExtensionBlock
{
    /// <summary>Where the resolver wrote the block in a run: the phase (the declarations, the inline arrays, the implied conformances) and the
    /// place in it. A whole run writes the blocks in the order of these by module.</summary>
    internal int Phase { get; set; }
    internal int Sequence { get; set; }

    public ExtendDecl Decl { get; internal set; }
    public ModuleSymbol Module { get; }
    public SymbolTable MethodScope { get; } // the FunctionSymbols of the extend methods, for the body check and cross-calls
    public FunctionSymbol[] Methods { get; internal set; }
    public TypeSymbol? Target { get; set; }

    /// <summary>The block's own type parameters, declared in <see cref="MethodScope"/>.</summary>
    public GenericParamSymbol[] Generics { get; internal set; } = [];

    /// <summary>The target as a type, <c>List&lt;T&gt;</c> with the block's own parameters; resolved
    /// by the sema on first use. <c>null</c> until then and for a plain target.</summary>
    public Sema.LyrType? TargetType { get; set; }

    /// <summary>The target is a built-in constructor — <c>T[]</c>, <c>?T</c>, a tuple:
    /// no symbol of its own, matched by shape.</summary>
    public bool IsConstructorTarget { get; set; }

    /// <summary>The fixations of another parameter's constraint that name the block's parameters (05
    /// §13 rule 2): <c>T</c> in <c>extend&lt;I :: [Iterator&lt;Item = T&gt;], T :: [Num]&gt; I</c>, the
    /// receiver's answer for <c>Item</c> once <c>I</c> is bound; <c>K</c> and <c>V</c> in
    /// <c>Item = (K, V)</c>, the answer matched against the pattern. Set by the checker.</summary>
    public (LyrType Pattern, GenericParamSymbol From, AssociatedTypeSymbol Member, GenericParamSymbol[] Named)[]? FixationBindings { get; set; }

    /// <summary>The block's parameters neither its target nor a fixation names: bound by nothing
    /// (LYR-SEM0170), so the block reaches no type. Set by the checker; <c>null</c> until asked.</summary>
    public GenericParamSymbol[]? UnboundParameters { get; set; }

    /// <summary>The block's parameters only its conformance names (05 §13 rule 9): <c>U</c> in
    /// <c>extend&lt;T, U :: [From&lt;T&gt;]&gt; T :: [Into&lt;U&gt;]</c> — bound by the instance a
    /// constraint asks for, or at a call of a member by the call. Set by the checker; <c>null</c>
    /// until asked.</summary>
    public GenericParamSymbol[]? OpenParameters { get; set; }

    /// <summary>The target is the block's own parameter, <c>extend&lt;T :: [I]&gt; T</c>: a
    /// blanket block, matched by its constraints alone.</summary>
    public bool IsBlanketTarget { get; set; }

    /// <summary>Synthesized unasked — the <c>Debug</c> every type gets where it can. The
    /// sema checks it muted and withdraws it where the fields give no rendering.</summary>
    public bool IsImplicit { get; internal set; }

    /// <summary>Takes the block for a declaration again: what the check found out about it is forgotten, the resolver's targets are set again.</summary>
    internal void Refill(ExtendDecl decl, FunctionSymbol[] methods, GenericParamSymbol[] generics, bool implicitly)
    {
        Decl = decl;
        Methods = methods;
        Generics = generics;
        IsImplicit = implicitly;
        Target = null;
        TargetType = null;
        IsConstructorTarget = false;
        IsBlanketTarget = false;
        FixationBindings = null;
        UnboundParameters = null;
        OpenParameters = null;
    }

    public ExtensionBlock(ExtendDecl decl, ModuleSymbol module, SymbolTable methodScope, FunctionSymbol[] methods)
    {
        Decl = decl;
        Module = module;
        MethodScope = methodScope;
        Methods = methods;
    }
}

/// <param name="Block">The block that declares it: a conformance block (<c>extend T :: [I]</c>)
/// scopes its members to the conformance, an inherent one does not.</param>
public readonly record struct ExtensionMethod(FunctionSymbol Symbol, ModuleSymbol Module, ExtensionBlock Block)
{
    public bool InConformanceBlock => Block.Decl.Interfaces.Length > 0;
}
