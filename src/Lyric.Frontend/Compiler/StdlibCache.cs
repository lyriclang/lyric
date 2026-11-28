using System.Text;
using Lyric.AST;
using Lyric.Core;
using Lyric.Ir.Interp;
using Lyric.Ir.Lowering;
using Lyric.Lexing;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Compiler;

/// <summary>
/// Caches parsed, resolved, and type-checked <c>std</c> snapshots across compilations
/// (for example across keystrokes in the language server).
///
/// <para>A snapshot is keyed by standard-library root, toolchain version, build facts, and
/// requested <c>std.*</c> imports, and is validated against on-disk file timestamps and lengths
/// before reuse. Attached <c>std</c> modules and symbols are shared read-only; every user
/// compilation runs against fresh child binding and type tables.</para>
/// </summary>
public sealed class StdlibCache
{
    private const int MaxEntries = 16;

    private readonly record struct CacheKey(string Root, string ToolchainVersion, BuildFacts Build, string ImportsKey);

    private readonly object _gate = new();
    private readonly Dictionary<CacheKey, StdlibSnapshot> _entries = new();
    private readonly LinkedList<CacheKey> _lru = new();

    private long _hits;
    private long _misses;

    public long Hits => Volatile.Read(ref _hits);
    public long Misses => Volatile.Read(ref _misses);

    /// <summary>Invalidates all cached snapshots.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lru.Clear();
        }
    }

    internal bool TryGetOrBuild(
        CompilerOptions options,
        IEnumerable<string> userTexts,
        out StdlibSnapshot? snapshot,
        out bool cacheHit)
    {
        snapshot = null;
        cacheHit = false;

        if (options.WarnDeps)
            return false;

        var fullRoot = Path.GetFullPath(options.StdlibRoot ?? StdlibLoader.DefaultRoot());
        if (!Directory.Exists(fullRoot))
            return false;

        if (HasOverlayUnderRoot(options.SourceOverlay, fullRoot))
            return false;

        var extraImports = CollectStdImports(userTexts);
        var importsKey = string.Join('\n', extraImports);
        var toolVersion = options.ToolchainVersion ?? ToolchainVersion.Value;
        var key = new CacheKey(fullRoot, toolVersion, options.Build, importsKey);

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.IsFresh())
                {
                    TouchLru(key);
                    Interlocked.Increment(ref _hits);
                    snapshot = existing;
                    cacheHit = true;
                    return true;
                }
                _entries.Remove(key);
                _lru.Remove(key);
            }
        }

        Interlocked.Increment(ref _misses);
        var built = BuildSnapshot(fullRoot, options, extraImports);
        if (built is null)
            return false;

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var raced) && raced.IsFresh())
            {
                TouchLru(key);
                snapshot = raced;
                return true;
            }

            if (_entries.ContainsKey(key))
            {
                _entries[key] = built;
                TouchLru(key);
            }
            else
            {
                while (_entries.Count >= MaxEntries && _lru.First is { } oldest)
                {
                    _entries.Remove(oldest.Value);
                    _lru.RemoveFirst();
                }
                _entries[key] = built;
                _lru.AddLast(key);
            }
        }

        snapshot = built;
        return true;
    }

    private void TouchLru(CacheKey key)
    {
        _lru.Remove(key);
        _lru.AddLast(key);
    }

    private static StdlibSnapshot? BuildSnapshot(
        string fullRoot,
        CompilerOptions options,
        IReadOnlyList<string> extraImports)
    {
        options.Cancellation.ThrowIfCancellationRequested();

        var seed = options.StdlibSeed is { } s && s.Serves(fullRoot) ? s : null;
        var sources = seed is not null ? seed.Fork() : new SourceManager();
        var diagnostics = new DiagnosticEngine(sources);
        var fromStdlib = StdlibLoader.ForRoot(fullRoot, sources, diagnostics, overlay: null, seed: seed);

        var compilation = new Compilation(sources, diagnostics)
        {
            WarnNative = false,
            ModuleLoader = modulePath => modulePath is ["std", ..] ? fromStdlib(modulePath) : null,
        };

        if (extraImports.Count > 0)
            compilation.PreloadModules(extraImports.Select(name => name.Split('.')));

        using var positionScope = CompilerPosition.Scope(sources);
        var binding = compilation.Resolve(options.Cancellation);
        options.Cancellation.ThrowIfCancellationRequested();

        var types = Semantics.Analyze(
            compilation, binding, diagnostics,
            singleProgram: false, ideQuery: false, cancellation: options.Cancellation);
        options.Cancellation.ThrowIfCancellationRequested();

        if (diagnostics.HasErrors || types.NestingExceeded)
            return null;

        ComptimeTable? comptime = null;
        if (types.ComptimeSites.Count > 0)
        {
            var embed = new EmbedReader(sources.GetPath, whyMissing: null, packageDirectories: []);
            var stdEvalOptions = options with { IdeQuery = false, EditorBudget = null };
            if (!SourceCompiler.EvaluateSites(compilation, binding, types, diagnostics, stdEvalOptions, embed, out comptime)
                || diagnostics.HasErrors)
                return null;
        }

        var stamps = StampStdFiles(sources, fullRoot);
        var loadedAsts = new Dictionary<ModuleSymbol, AST.Module>(ReferenceEqualityComparer.Instance);
        var asts = new Dictionary<ModuleSymbol, AST.Module>(ReferenceEqualityComparer.Instance);
        var native = new HashSet<ModuleSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var m in compilation.Modules)
        {
            asts[m] = compilation.AstOf(m);
            loadedAsts[m] = compilation.LoadedAstOf(m);
            if (compilation.IsNative(m)) native.Add(m);
        }
        var inlineArrayBlocks = new HashSet<AST.ExtendDecl>(ReferenceEqualityComparer.Instance);
        var inlineArrayLengths = new HashSet<int>();
        foreach (var block in compilation.InlineArrayBlocks)
        {
            inlineArrayBlocks.Add(block);
            if (block.Target is AST.ArrayType { Length: int len })
                inlineArrayLengths.Add(len);
        }

        return new StdlibSnapshot(
            fullRoot,
            sources,
            compilation.Builtins,
            compilation.Modules.ToArray(),
            asts,
            loadedAsts,
            native,
            compilation.Documentation,
            compilation.Extensions.Blocks.ToArray(),
            inlineArrayBlocks,
            inlineArrayLengths,
            binding,
            types,
            comptime,
            stamps);
    }

    private static string[] CollectStdImports(IEnumerable<string> userTexts)
    {
        var imports = new HashSet<string>(StringComparer.Ordinal);
        var sawYield = false;
        foreach (var text in userTexts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            var sm = new SourceManager();
            var de = new DiagnosticEngine(sm);
            var fid = sm.AddVirtual("", text);
            var tokens = TokenBuffer.Lex(sm, fid, de);
            for (var i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.TokenKind == TokenKind.Yield)
                    sawYield = true;
                if (tok.TokenKind != TokenKind.Import || i + 1 >= tokens.Count)
                    continue;
                if (tokens[i + 1].TokenKind != TokenKind.Identifier || !sm.Slice(tokens[i + 1].Span).SequenceEqual("std"))
                    continue;
                var j = i + 2;
                var prefix = new List<string> { "std" };
                while (j + 1 < tokens.Count
                    && tokens[j].TokenKind == TokenKind.Dot
                    && tokens[j + 1].TokenKind == TokenKind.Identifier)
                {
                    prefix.Add(sm.Slice(tokens[j + 1].Span).ToString());
                    j += 2;
                }
                imports.Add(string.Join('.', prefix));
                if (j < tokens.Count && tokens[j].TokenKind == TokenKind.LBrace)
                {
                    j = CollectGroupStdImports(tokens, sm, j, prefix, imports);
                }
                i = j - 1;
            }
        }
        if (sawYield) imports.Add("std.task");

        if (imports.Count == 0) return [];
        var list = imports.ToArray();
        Array.Sort(list, StringComparer.Ordinal);
        return list;
    }

    private static int CollectGroupStdImports(
        IReadOnlyList<Token> tokens, SourceManager sm, int braceIndex, List<string> rootPrefix, HashSet<string> imports)
    {
        var stack = new Stack<List<string>>();
        stack.Push(rootPrefix);
        var j = braceIndex + 1;
        while (j < tokens.Count && stack.Count > 0)
        {
            if (tokens[j].TokenKind == TokenKind.RBrace)
            {
                stack.Pop();
                j++;
                continue;
            }
            if (tokens[j].TokenKind == TokenKind.Semicolon)
                break;
            if (tokens[j].TokenKind != TokenKind.Identifier)
            {
                j++;
                continue;
            }

            var current = stack.Peek();
            var segs = new List<string>(current) { sm.Slice(tokens[j].Span).ToString() };
            j++;
            while (j + 1 < tokens.Count
                && tokens[j].TokenKind == TokenKind.Dot
                && tokens[j + 1].TokenKind == TokenKind.Identifier)
            {
                segs.Add(sm.Slice(tokens[j + 1].Span).ToString());
                j += 2;
            }
            if (j < tokens.Count && tokens[j].TokenKind == TokenKind.LBrace)
            {
                imports.Add(string.Join('.', segs));
                stack.Push(segs);
                j++;
            }
            else if (segs[^1] != "self")
            {
                if (segs.Count > current.Count + 1)
                    imports.Add(string.Join('.', segs.Take(segs.Count - 1)));
                imports.Add(string.Join('.', segs));
            }
        }
        return j;
    }

    private static bool HasOverlayUnderRoot(IReadOnlyDictionary<string, string>? overlay, string fullRoot)
    {
        if (overlay is null || overlay.Count == 0) return false;
        var rootPrefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        foreach (var key in overlay.Keys)
        {
            var full = Path.GetFullPath(key);
            if (full.StartsWith(rootPrefix, PathComparison))
                return true;
        }
        return false;
    }

    private static (string Path, DateTime WrittenUtc, long Length)[] StampStdFiles(SourceManager sources, string fullRoot)
    {
        var rootPrefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        var list = new List<(string, DateTime, long)>();
        for (var i = 1; i <= sources.FileCount; i++)
        {
            var path = sources.GetPath(new FileId(i));
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) continue;
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(rootPrefix, PathComparison)) continue;
            var info = new FileInfo(full);
            list.Add((full, info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue, info.Exists ? info.Length : -1));
        }
        return [.. list];
    }

    internal static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
}

internal sealed class StdlibSnapshot
{
    public string Root { get; }
    public SourceManager Sources { get; }
    public SymbolTable Builtins { get; }
    public IReadOnlyList<ModuleSymbol> Modules { get; }
    public IReadOnlyDictionary<ModuleSymbol, AST.Module> Asts { get; }
    public IReadOnlyDictionary<ModuleSymbol, AST.Module> LoadedAsts { get; }
    public IReadOnlySet<ModuleSymbol> Native { get; }
    public DocumentationTable Documentation { get; }
    public IReadOnlyList<ExtensionBlock> Extensions { get; }
    public IReadOnlySet<AST.ExtendDecl> InlineArrayBlocks { get; }
    public IReadOnlySet<int> InlineArrayLengths { get; }
    public BindingResult Binding { get; }
    public TypeResult Types { get; }
    public ComptimeTable? Comptime { get; }
    private readonly (string Path, DateTime WrittenUtc, long Length)[] _stamps;

    public StdlibSnapshot(
        string root,
        SourceManager sources,
        SymbolTable builtins,
        IReadOnlyList<ModuleSymbol> modules,
        IReadOnlyDictionary<ModuleSymbol, AST.Module> asts,
        IReadOnlyDictionary<ModuleSymbol, AST.Module> loadedAsts,
        IReadOnlySet<ModuleSymbol> native,
        DocumentationTable documentation,
        IReadOnlyList<ExtensionBlock> extensions,
        IReadOnlySet<AST.ExtendDecl> inlineArrayBlocks,
        IReadOnlySet<int> inlineArrayLengths,
        BindingResult binding,
        TypeResult types,
        ComptimeTable? comptime,
        (string Path, DateTime WrittenUtc, long Length)[] stamps)
    {
        Root = root;
        Sources = sources;
        Builtins = builtins;
        Modules = modules;
        Asts = asts;
        LoadedAsts = loadedAsts;
        Native = native;
        Documentation = documentation;
        Extensions = extensions;
        InlineArrayBlocks = inlineArrayBlocks;
        InlineArrayLengths = inlineArrayLengths;
        Binding = binding;
        Types = types;
        Comptime = comptime;
        _stamps = stamps;
    }

    public bool IsFresh()
    {
        foreach (var (path, written, length) in _stamps)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LastWriteTimeUtc != written || info.Length != length)
                return false;
        }
        return true;
    }

    public void AttachTo(Compilation compilation) =>
        compilation.AttachCached(
            Modules,
            Asts,
            LoadedAsts,
            Native,
            Documentation,
            Extensions,
            InlineArrayBlocks,
            InlineArrayLengths);
}
