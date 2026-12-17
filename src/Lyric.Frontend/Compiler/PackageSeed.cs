using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Compiler;

/// <summary>
/// The last complete check of a package, offered to a query on one of its modules: the modules the
/// queried module imports (transitively) are attached as they are, checked, instead of being read,
/// resolved and checked again.
///
/// <para>What is reused is the closure of the module's imports and nothing else — never the module
/// itself, and never a module that imports it: what those registered globally (blocks of
/// <c>extend</c>, conformances) stays out of the query's registry because the blocks are filtered by
/// the module that declares them when they are attached. The tables of the check, which cannot be
/// filtered, are shared as parents; see the report of the spike for which of them can still show
/// something of the old module.</para>
///
/// <para>The standard library snapshot the package was checked against travels with the seed: the
/// symbols of the attached modules point into it, so the query must use it and no other.</para>
/// </summary>
public sealed class PackageSeed
{
    private readonly record struct Stamp(string Path, string Text, bool FromOverlay, DateTime WrittenUtc, long Length);

    internal SemanticModel Model { get; }
    internal SourceManager Sources { get; }
    internal StdlibSnapshot Std { get; }

    private readonly HashSet<ModuleSymbol> _stdModules;
    private readonly HashSet<ExtensionBlock> _stdBlocks;
    private readonly Dictionary<ModuleSymbol, Stamp> _stamps = new(ReferenceEqualityComparer.Instance);

    private readonly string _key;

    // What a query would work out again and again from the seed alone. The seed is replaced by every
    // package analysis, so nothing here outlives what it was computed from.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ModuleSymbol, ModuleSymbol[]> _importsOf =
        new(ReferenceEqualityComparer.Instance);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _missing = new(StringComparer.Ordinal);
    private readonly HashSet<ModuleSymbol> _ofPackage;
    private int _importWalks;
    private int _diskProbes;

    /// <summary>How many modules had their imports looked up in the package's tables, over all queries
    /// this seed has served: a query that finds them already looked up adds nothing.</summary>
    public int ImportWalks => Volatile.Read(ref _importWalks);

    /// <summary>How many times a query asked the module loader — the disk — for a name under a module
    /// of this seed and found nothing: what an import of one item of a module looks for as a module
    /// first.</summary>
    public int DiskProbes => Volatile.Read(ref _diskProbes);

    /// <summary>Whether this seed already knows that <paramref name="name"/> is no module: the loader
    /// looked for it once under this seed and found nothing. A file that appears later changes a
    /// watched directory, and the analysis that follows makes a new seed.</summary>
    internal bool KnownMissing(string name) => _missing.ContainsKey(name);

    internal void RememberMissing(string name)
    {
        Interlocked.Increment(ref _diskProbes);
        _missing[name] = 0;
    }

    /// <summary>The modules a module of the package imports, as the package's tables resolved them:
    /// the same for every query, so worked out once.</summary>
    internal IReadOnlyList<ModuleSymbol>? ImportsOfCached(ModuleSymbol module) =>
        _ofPackage.Contains(module) ? ImportsOf(module) : null;

    private ModuleSymbol[] ImportsOf(ModuleSymbol module)
    {
        if (_importsOf.TryGetValue(module, out var known)) return known;
        var comp = Model.Compilation;
        var found = new List<ModuleSymbol>();
        foreach (var import in Compilation.AllImports(comp.AstOf(module)))
            found.AddRange(comp.ImportedModules(module, import));
        Interlocked.Increment(ref _importWalks);
        return _importsOf.GetOrAdd(module, found.ToArray());
    }

    internal PackageSeed(SemanticModel model, SourceManager sources, StdlibSnapshot std, CompilerOptions options)
    {
        var overlay = options.SourceOverlay;
        _key = KeyOf(options);
        Model = model;
        _ofPackage = new HashSet<ModuleSymbol>(model.Compilation.Modules, ReferenceEqualityComparer.Instance);
        Sources = sources;
        Std = std;
        _stdModules = new HashSet<ModuleSymbol>(std.Modules, ReferenceEqualityComparer.Instance);
        _stdBlocks = new HashSet<ExtensionBlock>(std.Extensions, ReferenceEqualityComparer.Instance);
        foreach (var module in model.Compilation.Modules)
        {
            if (_stdModules.Contains(module)) continue;
            var file = model.Compilation.AstOf(module).Span.File;
            if (!file.IsValid) continue;
            var path = sources.GetPath(file);
            if (!Path.IsPathRooted(path)) continue;
            var info = new FileInfo(path);
            _stamps[module] = new Stamp(path, sources.GetText(file), overlay is not null && overlay.ContainsKey(path),
                info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue, info.Exists ? info.Length : -1);
        }
    }

    /// <summary>
    /// What of the options decides which modules a package has and what they mean: where the
    /// standard library and the packages lie, who may import whom, the target and profile the
    /// build facts and the toolchain name. A seed answers only for options of the same key; this is
    /// the one place that says what "the same" is.
    /// </summary>
    internal static string KeyOf(CompilerOptions o)
    {
        static string Map(IReadOnlyDictionary<string, string>? map) =>
            map is null ? "-" : string.Join(';', map.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value));
        var dependencies = o.PackageDependencies is null ? "-" : string.Join(';',
            o.PackageDependencies.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => e.Key + ":" + string.Join(',', e.Value.Order(StringComparer.Ordinal))));
        return string.Join('\n',
            Path.GetFullPath(o.StdlibRoot ?? StdlibLoader.DefaultRoot()),
            o.ToolchainVersion ?? ToolchainVersion.Value,
            o.Build.ToString(),
            o.SourceRoot ?? "-",
            Map(o.PackageRoots), Map(o.PackageTestRoots), Map(o.PackageGenRoots), Map(o.PackageBindingRoots),
            dependencies,
            o.RootPackage ?? "-",
            o.WarnDeps ? "warn-deps" : "-",
            o.Library ? "library" : "-");
    }

    /// <summary>Whether this seed may answer a query made under <paramref name="options"/>: the
    /// same key, and the standard library files as the snapshot read them.</summary>
    public bool Serves(CompilerOptions options) => KeyOf(options) == _key && Std.IsFresh();

    /// <summary>Whether the file of a module reads now as it read when the package was checked:
    /// the open buffer's text where there is one, the file otherwise.</summary>
    private bool Fresh(ModuleSymbol module, IReadOnlyDictionary<string, string>? overlay)
    {
        if (!_stamps.TryGetValue(module, out var stamp)) return false;
        if (overlay is not null && overlay.TryGetValue(stamp.Path, out var open))
            return string.Equals(open, stamp.Text, StringComparison.Ordinal);
        var info = new FileInfo(stamp.Path);
        if (!info.Exists) return false;
        if (!stamp.FromOverlay && info.LastWriteTimeUtc == stamp.WrittenUtc && info.Length == stamp.Length) return true;
        try { return string.Equals(File.ReadAllText(stamp.Path), stamp.Text, StringComparison.Ordinal); }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// The modules a query on <paramref name="moduleName"/> may take from the package: what its
    /// buffer imports now, transitively, that is no standard library module of the snapshot, whose
    /// own file and whose imports' files read as they did. <c>null</c> where the answer is "none":
    /// the module is not in the package, or the buffer reaches itself through its imports (a
    /// cycle, which the query reports as it always did).
    /// </summary>
    internal IReadOnlyList<ModuleSymbol>? ClosureFor(string? moduleName, Module entryAst,
        IReadOnlyDictionary<string, string>? overlay)
    {
        var comp = Model.Compilation;
        var self = comp.FindModule((moduleName ?? "main").Split('.'));
        if (self is null) return null;

        var order = new List<ModuleSymbol>();
        var memo = new Dictionary<ModuleSymbol, bool>(ReferenceEqualityComparer.Instance);
        var reachesSelf = false;

        bool Valid(ModuleSymbol m)
        {
            if (_stdModules.Contains(m)) return true;
            if (ReferenceEquals(m, self)) { reachesSelf = true; return false; }
            if (memo.TryGetValue(m, out var known)) return known;
            memo[m] = false; // an import cycle ends here instead of looping
            var ok = Fresh(m, overlay);
            foreach (var next in ImportsOf(m))
                if (!Valid(next)) ok = false;
            memo[m] = ok;
            if (ok) order.Add(m);
            return ok;
        }

        foreach (var import in Compilation.AllImports(entryAst))
            foreach (var imported in comp.ImportedModules(self, import))
                Valid(imported);

        // the module the compiler adds for a program with coroutines, when the package had to load
        // it beside the snapshot
        if (comp.FindModule(["std", "task"]) is { } task && !_stdModules.Contains(task))
            Valid(task);

        return reachesSelf ? null : order;
    }

    /// <summary>The tables a query's own tables hang from: the package's where modules are
    /// attached, the snapshot's alone otherwise.</summary>
    internal Resolver.BindingResult BindingFor(IReadOnlyList<ModuleSymbol>? closure) =>
        closure is { Count: > 0 } ? Model.Binding : Std.Binding;

    internal Sema.TypeResult TypesFor(IReadOnlyList<ModuleSymbol>? closure) =>
        closure is { Count: > 0 } ? Model.Types : Std.Types;

    /// <summary>Hands the closure to a new compilation, beside the snapshot's modules: the
    /// modules with their trees, the blocks of <c>extend</c> their modules declare, the inline
    /// array blocks the package synthesized.</summary>
    internal void AttachTo(Compilation target, IReadOnlyList<ModuleSymbol> closure)
    {
        if (closure.Count == 0) return;
        var from = Model.Compilation;
        var asts = new Dictionary<ModuleSymbol, Module>(ReferenceEqualityComparer.Instance);
        var loaded = new Dictionary<ModuleSymbol, Module>(ReferenceEqualityComparer.Instance);
        foreach (var module in closure)
        {
            asts[module] = from.AstOf(module);
            loaded[module] = from.LoadedAstOf(module);
        }
        var set = new HashSet<ModuleSymbol>(closure, ReferenceEqualityComparer.Instance);

        // by the module that declares them; the package's registry holds the old module's blocks
        // and its importers' too, and a conformance block reaches every module of a program
        var blocks = from.Extensions.Blocks
            .Where(b => !_stdBlocks.Contains(b) && (set.Contains(b.Module) || from.InlineArrayBlocks.Contains(b.Decl)))
            .ToArray();

        var inline = new HashSet<ExtendDecl>(ReferenceEqualityComparer.Instance);
        var lengths = new HashSet<int>();
        foreach (var block in from.InlineArrayBlocks)
        {
            if (Std.InlineArrayBlocks.Contains(block)) continue;
            inline.Add(block);
            if (block.Target is ArrayType { Length: int len }) lengths.Add(len);
        }

        target.AttachCached(closure, asts, loaded, new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance),
            from.Documentation, blocks, inline, lengths);
    }
}
