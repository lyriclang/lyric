using Lyric.AST;
using Lyric.Core;
using Lyric.Resolver;

namespace Lyric.Sema;

/// <summary>The tables of the checked code of one module: what is written about its nodes while it is checked. Removing
/// a module from a result is removing its container; nothing of another module is in it.</summary>
internal sealed class ModuleTables(ModuleSymbol? module)
{
    /// <summary><c>null</c> for the container of the nodes no module of the compilation holds.</summary>
    public ModuleSymbol? Module { get; } = module;

    public readonly Dictionary<Expr, LyrType> Types = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, Symbol> Refs = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, LyrType[]> TypeArguments = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<Node, LyrType[]> DeclaredThrows = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, LyrType[]> CallThrows = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CatchClause, LyrType> CatchTypes = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CatchClause, LyrType[]> CatchSets = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<TypePattern, LyrType> TypesTested = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<FunctionDecl> ThrowsAtCall = new(ReferenceEqualityComparer.Instance);
    /// <summary>The pulls — a <c>resume</c> or a <c>next()</c> — whose coroutine may throw.
    ///
    /// <para>Recorded by the checker because it is the pass that knows the receiver's TYPE, and
    /// read by the exception analysis, which is the pass that knows what handles it. The throw
    /// site of a coroutine is the pull, never the call: a call builds a suspended frame and runs
    /// nothing.</para></summary>
    public readonly Dictionary<Node, LyrType[]> ThrowingPulls = new(ReferenceEqualityComparer.Instance);
    public readonly HashSet<Node> ExhaustiveMatches = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<TypeSetPattern, LyrType[]> TypeSets = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<VariantPattern, TypeSymbol> PatternAliases = new(ReferenceEqualityComparer.Instance);
    public readonly Dictionary<CallExpr, StructInitExpr> Shorthands = new(ReferenceEqualityComparer.Instance);
}

/// <summary>Finds the container of a node. A node belongs to the module whose file it stands in — a file made for a
/// derived block or a macro counts as the file it was made from —, except a node of a body parsed again, which belongs to
/// the module that asked for it. Where that is another module than the file's, the body's nodes are registered when it is
/// parsed, before anything is written about them.</summary>
internal sealed class ModuleIndex
{
    private Compilation? _compilation;
    private readonly Dictionary<ModuleSymbol, ModuleTables> _byModule = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Node, ModuleTables> _reparsed = new(ReferenceEqualityComparer.Instance);
    private readonly ModuleTables _unplaced = new(null);
    private ModuleTables?[] _byFile = new ModuleTables?[64];
    private bool[] _fileHasReparsed = new bool[64];

    public void Use(Compilation compilation) => _compilation = compilation;

    /// <summary>How many nodes of bodies parsed again for another module than their file's are registered. The map lives
    /// and dies with the result.</summary>
    public int ReparsedNodes => _reparsed.Count;

    public ModuleTables Of(Node node)
    {
        var file = node.Span.File;
        var at = file.Value;
        // only a file a body was parsed again from can hold a node that is not its module's
        if ((uint)at < (uint)_fileHasReparsed.Length && _fileHasReparsed[at] && _reparsed.TryGetValue(node, out var asked)) return asked;
        if ((uint)at < (uint)_byFile.Length && _byFile[at] is { } known) return known;
        return Place(file);
    }

    public ModuleSymbol? ReparsedModuleOf(Node node) => _reparsed.TryGetValue(node, out var tables) ? tables.Module : null;

    public void Reparsed(Node root, ModuleSymbol owner)
    {
        var tables = For(owner);
        // the file already leads there: nothing to keep
        if (ReferenceEquals(tables, Place(root.Span.File))) return;
        var at = root.Span.File.Value;
        if (at >= 0)
        {
            if (at >= _fileHasReparsed.Length) Array.Resize(ref _fileHasReparsed, Math.Max(at + 1, _fileHasReparsed.Length * 2));
            _fileHasReparsed[at] = true;
        }
        var walk = new Stack<Node>();
        walk.Push(root);
        while (walk.TryPop(out var node))
        {
            _reparsed[node] = tables;
            foreach (var child in AstChildren.Of(node)) walk.Push(child);
        }
    }

    /// <summary>Every container, in the compilation's module order and last the one of no module: the order every walk over
    /// a whole table takes, so that what comes of it does not hang on a hash.</summary>
    public IEnumerable<ModuleTables> InOrder()
    {
        if (_compilation is not null)
            foreach (var module in _compilation.Modules)
                if (_byModule.TryGetValue(module, out var tables))
                    yield return tables;
        yield return _unplaced;
    }

    private ModuleTables For(ModuleSymbol module)
    {
        if (!_byModule.TryGetValue(module, out var tables)) _byModule[module] = tables = new ModuleTables(module);
        return tables;
    }

    private ModuleTables Place(FileId file)
    {
        if (_compilation is null || !file.IsValid) return _unplaced;
        var written = file;
        for (var hops = 0; hops < 16 && _compilation.Sources.OriginOf(written) is { } made; hops++) written = made.At.File;
        var found = _unplaced;
        foreach (var module in _compilation.Modules)
            if (_compilation.AstOf(module).Span.File == written)
            {
                found = For(module);
                break;
            }
        if (file.Value >= _byFile.Length) Array.Resize(ref _byFile, Math.Max(file.Value + 1, _byFile.Length * 2));
        _byFile[file.Value] = found;
        return found;
    }
}
