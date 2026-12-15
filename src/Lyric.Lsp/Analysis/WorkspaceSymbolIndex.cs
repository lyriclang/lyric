using System.Collections.Concurrent;
using Lyric.AST;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;
using Lyric.Parsing;
using Lyric.Resolver;

namespace Lyric.Lsp.Analysis;

/// <summary>One indexed symbol from a workspace module.</summary>
public sealed record IndexedSymbol(
    string Name,
    SymbolKind Kind,
    string Path,
    string Uri,
    Protocol.Range Range,
    string? ContainerName);

/// <summary>One public top-level export eligible for auto-import suggestions/fixes.</summary>
public sealed record ExportedSymbol(
    string Name,
    string ModuleName,
    string FilePath,
    CompletionItemKind CompletionKind,
    string? Detail,
    string? Documentation);

/// <summary>
/// Persistent per-file workspace symbol and public-export index updated incrementally whenever a
/// compilation completes, avoiding full-AST flattening on every <c>workspace/symbol</c> query and
/// enabling auto-import completions and quick fixes across modules.
/// </summary>
public sealed class WorkspaceSymbolIndex
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<IndexedSymbol>> _symbolsByFile =
        new(DocumentUri.PathComparer);

    private readonly ConcurrentDictionary<string, IReadOnlyList<ExportedSymbol>> _exportsByFile =
        new(DocumentUri.PathComparer);

    private Task<StdlibSeed>? _stdSeed;
    private IReadOnlyList<ExportedSymbol>? _stdExports;
    private readonly object _stdLock = new();

    private IReadOnlyList<ExportedSymbol>? Std()
    {
        if (_stdExports is { } scanned) return scanned;
        if (_stdSeed is not { } task) return null;
        lock (_stdLock)
        {
            if (_stdExports is { } again) return again;
            // asked on a request's own task, not the read loop: waiting for the parse is the cost of the first answer
            if (!task.IsCompleted && !task.Wait(TimeSpan.FromSeconds(10))) return null;
            return task.IsCompletedSuccessfully ? _stdExports = ScanStdlib(task.Result) : null;
        }
    }

    /// <summary>Reads the names the standard library exports, from its parsed modules, the first time they
    /// are asked for. A compile loads only the library modules a program reaches, so the exports of the
    /// others — <c>readText</c> of <c>std.fs</c> — are not in any compilation to read them from.</summary>
    public void UseStdlib(Task<StdlibSeed> seed) => _stdSeed = seed;

    public void WarmStdlib() => _ = Std();

    private static IReadOnlyList<ExportedSymbol> ScanStdlib(StdlibSeed seed)
    {
        var found = new List<ExportedSymbol>();
        var std = Path.Combine(seed.Root, "std");
        foreach (var (file, module) in seed.Library)
        {
            var relative = Path.GetRelativePath(std, file);
            var moduleName = "std." + string.Join('.', relative[..^Path.GetExtension(relative).Length]
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            // the prelude is in scope in every file: there is nothing to import from it
            if (moduleName == "std.prelude") continue;
            foreach (var decl in module.Ast.Declarations)
            {
                var kind = decl switch
                {
                    FunctionDecl { Visibility: VisibilityWord.Pub, IsMacro: false } => CompletionItemKind.Function,
                    StructDecl { Visibility: VisibilityWord.Pub } => CompletionItemKind.Struct,
                    EnumDecl { Visibility: VisibilityWord.Pub } => CompletionItemKind.Enum,
                    InterfaceDecl { Visibility: VisibilityWord.Pub } => CompletionItemKind.Interface,
                    ClassDecl { Visibility: VisibilityWord.Pub } => CompletionItemKind.Class,
                    TypeAliasDecl { Visibility: VisibilityWord.Pub } => CompletionItemKind.Class,
                    GlobalBindingDecl { Visibility: VisibilityWord.Pub } => CompletionItemKind.Constant,
                    _ => (CompletionItemKind?)null,
                };
                if (kind is null || decl is not INamedDecl named) continue;
                var name = decl is GlobalBindingDecl g ? g.Binding.Name : named.Name;
                found.Add(new ExportedSymbol(name, moduleName, file, kind.Value, null, module.Documentation.Of(decl)));
            }
        }
        return found;
    }

    public int SymbolCount
    {
        get
        {
            var total = 0;
            foreach (var list in _symbolsByFile.Values) total += list.Count;
            return total;
        }
    }

    public void UpdateCompilation(SemanticModel model, SourceManager sources)
    {
        foreach (var module in model.Compilation.Modules)
        {
            var native = model.Compilation.IsNative(module);
            var ast = model.Compilation.AstOf(module);
            if (!ast.Span.File.IsValid || model.Compilation.IsSynthesized(ast.Span.File)) continue;
            // the library is read from its own parse; a dependency's modules the program reaches are
            // read here, for their exports alone — no outline of them is the workspace's
            if (native && module.FullName.StartsWith("std.", StringComparison.Ordinal)) continue;

            var path = Path.GetFullPath(sources.GetPath(ast.Span.File));
            var uri = DocumentUri.FromFilePath(path);

            if (!native)
            {
                var outlined = DocumentSymbolProvider.Of(sources, ast);
                var indexed = new List<IndexedSymbol>();
                Flatten(outlined, container: null, path, uri, indexed);
                _symbolsByFile[path] = indexed;
            }

            var exports = new List<ExportedSymbol>();
            foreach (var sym in module.Members.Symbols)
            {
                if (sym is ErrorSymbol or ImportBindingSymbol) continue;
                var isPub = sym switch
                {
                    TypeSymbol ts => ts.Visibility == Visibility.Public,
                    FunctionSymbol fn => fn.Visibility == Visibility.Public,
                    GlobalSymbol { Declaration: GlobalBindingDecl g } => g.Visibility == VisibilityWord.Pub,
                    _ => false,
                };
                if (!isPub) continue;
                var detail = CompletionProvider.SignatureDetail(model, sym);
                var doc = sym.Declaration is { } d ? model.Documentation.Of(d) : null;
                exports.Add(new ExportedSymbol(
                    sym.Name,
                    module.FullName,
                    path,
                    CompletionProvider.KindOf(sym),
                    detail,
                    doc));
            }
            _exportsByFile[path] = exports;
        }
    }

    public void RemoveFile(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            _symbolsByFile.TryRemove(full, out _);
            _exportsByFile.TryRemove(full, out _);
        }
        catch (ArgumentException) { }
    }

    public IReadOnlyList<SymbolInformation> Query(string query, int limit = 512)
    {
        var matches = new List<(int Score, IndexedSymbol Item)>();
        var seen = new HashSet<(string Path, int Line, int Character, string Name)>();

        foreach (var list in _symbolsByFile.Values)
        {
            foreach (var sym in list)
            {
                var score = ScoreMatch(sym.Name, query);
                if (score < 0) continue;
                if (!seen.Add((sym.Path, sym.Range.Start.Line, sym.Range.Start.Character, sym.Name))) continue;
                matches.Add((score, sym));
            }
        }

        matches.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            cmp = a.Item.Name.Length.CompareTo(b.Item.Name.Length);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Item.Name, b.Item.Name);
        });

        var count = Math.Min(matches.Count, limit);
        var result = new List<SymbolInformation>(count);
        for (var i = 0; i < count; i++)
        {
            var sym = matches[i].Item;
            result.Add(new SymbolInformation
            {
                Name = sym.Name,
                Kind = sym.Kind,
                Location = new Location { Uri = sym.Uri, Range = sym.Range },
                ContainerName = sym.ContainerName,
            });
        }
        return result;
    }

    public IReadOnlyList<ExportedSymbol> FindExportsByName(string name)
    {
        var found = new List<ExportedSymbol>();
        foreach (var list in _exportsByFile.Values)
        {
            foreach (var exp in list)
            {
                if (string.Equals(exp.Name, name, StringComparison.Ordinal))
                    found.Add(exp);
            }
        }
        // the library's own, unless a compile already gave the same name of the same module
        if (Std() is { } library)
            foreach (var exp in library)
                if (string.Equals(exp.Name, name, StringComparison.Ordinal)
                    && !found.Exists(f => f.ModuleName == exp.ModuleName))
                    found.Add(exp);
        return found;
    }

    public IEnumerable<ExportedSymbol> AllPublicExports()
    {
        var seen = new HashSet<(string, string)>();
        foreach (var list in _exportsByFile.Values)
            foreach (var exp in list)
            {
                seen.Add((exp.ModuleName, exp.Name));
                yield return exp;
            }
        if (Std() is { } library)
            foreach (var exp in library)
                if (seen.Add((exp.ModuleName, exp.Name)))
                    yield return exp;
    }

    private static int ScoreMatch(string name, string query)
    {
        if (string.IsNullOrEmpty(query)) return 0;
        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase)) return 3;
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 1;
        return -1;
    }

    private static void Flatten(
        IReadOnlyList<DocumentSymbol> symbols, string? container, string path, string uri,
        List<IndexedSymbol> target)
    {
        foreach (var sym in symbols)
        {
            target.Add(new IndexedSymbol(sym.Name, sym.Kind, path, uri, sym.SelectionRange, container));
            if (sym.Children is { } children)
                Flatten(children, sym.Name, path, uri, target);
        }
    }
}
