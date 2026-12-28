using System.Text.RegularExpressions;
using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric5.Doc;

namespace Lyric5.Build;

/// <summary>
/// The package's tests as its source alone says them: every file under <c>src/</c> and
/// <c>tests/</c> parsed and nothing resolved, so that a test run compiles only what its tests
/// reach. <see cref="Read"/> answers only where the syntax is certain to say what the compiler
/// would; anything else is <c>null</c>, and the package is compiled to find its tests.
/// </summary>
internal sealed partial class TestScan
{
    private readonly Dictionary<string, Module> _modules;

    private TestScan(Dictionary<string, Module> modules, IReadOnlyList<TestCase> tests)
    {
        _modules = modules;
        Tests = tests;
    }

    /// <summary>The tests in the order they run: module by module in the order of their paths, each
    /// module's in the order they are written.</summary>
    public IReadOnlyList<TestCase> Tests { get; }

    /// <summary>The package's modules that neither importing those of <paramref name="tests"/> nor
    /// the programs of <paramref name="docs"/> loads, in the order of their paths.</summary>
    public IReadOnlyList<string> Unreached(IEnumerable<TestCase> tests, IEnumerable<DocTest>? docs = null)
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<string>(tests.Select(t => t.Module));
        foreach (var doc in docs ?? []) Imported(doc, open);
        while (open.TryPop(out var name))
        {
            if (!_modules.TryGetValue(name, out var module) || !reached.Add(name)) continue;
            foreach (var import in module.Declarations.OfType<ImportDecl>())
                Loaded(import, open);
        }
        return _modules.Keys.Where(m => !reached.Contains(m)).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The package's modules a doc-test's program imports. Its module is one of them only
    /// where the program says so. A program that is to fail, is left out or does not parse vouches
    /// for none.</summary>
    private void Imported(DocTest doc, Stack<string> found)
    {
        if (doc.Snippet.Kind is SnippetKind.CompileFail or SnippetKind.Ignore) return;
        var sources = new SourceManager();
        var diagnostics = new DiagnosticEngine(sources);
        var program = ParsedModule.Parse(sources, sources.AddVirtual(doc.Name, doc.Program), diagnostics).Ast;
        if (diagnostics.HasErrors) return;
        foreach (var import in program.Declarations.OfType<ImportDecl>()) Loaded(import, found);
    }

    /// <summary>The package's modules <paramref name="import"/> certainly loads. A name it takes
    /// from a module is not looked for as a module of its own: too few is safe, a module too many
    /// would count as checked and not be.</summary>
    private void Loaded(ImportDecl import, Stack<string> found)
    {
        var path = string.Join('.', import.Path);
        if (_modules.ContainsKey(path)) found.Push(path);
        else if (import.Clause is ImportSelective items) Below(path, items.EffectiveItems());

        void Below(string prefix, IEnumerable<ImportNode> nodes)
        {
            foreach (var node in nodes)
            {
                var name = $"{prefix}.{string.Join('.', node.Path)}";
                if (_modules.ContainsKey(name)) found.Push(name);
                else if (node is ImportSubgroup group) Below(name, group.Items);
            }
        }
    }

    /// <summary>Reads the tests of <paramref name="project"/>, a test without a timeout of its own
    /// given <paramref name="timeout"/> seconds. <c>null</c> where only a compilation can tell: a
    /// file does not parse; an attribute may be a macro's; <c>Test</c> or a name it goes by may mean
    /// something else; a test carries <c>@When</c>, a field that is no literal, or a form a test
    /// may not have.</summary>
    public static TestScan? Read(Project project, long timeout)
    {
        var (files, options) = TestRun.PackageUnit(project);
        var sources = new SourceManager();
        var diagnostics = new DiagnosticEngine(sources);
        var modules = new Dictionary<string, Module>(StringComparer.Ordinal);
        foreach (var (file, name) in files)
        {
            var module = ParsedModule.Parse(sources, sources.AddFromDisk(file), diagnostics).Ast;
            if (diagnostics.HasErrors || !modules.TryAdd(name, module)) return null;
        }

        // what the other packages and std declare and rename, by their text
        var others = new[] { options.StdlibRoot }
            .Concat(options.PackageRoots?.Where(r => r.Key != project.Name).Select(r => r.Value) ?? [])
            .Distinct()
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "*.lyr", SearchOption.AllDirectories))
            .Select(File.ReadAllText)
            .ToList();
        var renames = modules.Values.SelectMany(RenamesOf)
            .Concat(others.SelectMany(text => Rename().Matches(text).Select(m => (m.Groups[1].Value, m.Groups[2].Value))))
            .ToList();

        var macros = Names(renames, modules.Values.SelectMany(m => m.Declarations.OfType<FunctionDecl>())
            .Where(f => f.IsMacro).Select(f => f.Name)
            .Concat(others.SelectMany(text => Macro().Matches(text).Select(m => m.Groups[1].Value))));
        var test = Names(renames, ["Test"]);
        var when = Names(renames, ["When"]);

        // a module a build script wrote is not read here: one that may hold a test is the compiler's
        if (options.PackageGenRoots?.GetValueOrDefault(project.Name) is { } gen
            && Directory.EnumerateFiles(gen, "*.lyr", SearchOption.AllDirectories)
                .Any(file => Mark().Matches(File.ReadAllText(file)).Any(m => test.Contains(m.Groups[1].Value))))
            return null;

        var found = new List<TestCase>();
        foreach (var (name, module) in modules.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            if (module.Declarations.SelectMany(AttributesOf).Any(a => a.Path.Length == 1 && macros.Contains(a.Path[0])))
                return null;
            if (module.Declarations.OfType<INamedDecl>().Any(d => test.Contains(d.Name))) return null;
            // 'std.core' and the names this module knows it by
            var core = new HashSet<string>(StringComparer.Ordinal) { "std.core" };
            foreach (var import in module.Declarations.OfType<ImportDecl>())
            {
                if (string.Join('.', import.Path) == "std.core")
                {
                    if (import.Clause is ImportAlias alias) core.Add(alias.Alias);
                }
                else if (Bound(import).Any(test.Contains)) return null;
            }

            // the package's root module holds no tests (TestRun.Marked)
            if (!name.Contains('.')) continue;
            foreach (var function in module.Declarations.OfType<FunctionDecl>())
            {
                var marks = function.Attributes.Where(a => test.Contains(a.Path[^1])).ToList();
                if (marks.Count == 0) continue;
                if (marks is not [var mark]
                    || (mark.Path.Length > 1 && !core.Contains(string.Join('.', mark.Path[..^1])))
                    || function.Visibility == VisibilityWord.Private
                    || function.Parameters.Length > 0 || function.Generics.Length > 0 || function.Body is null
                    || function.ReturnType is not null and not NamedType { Path: ["void"] }
                    || module.Attributes.Concat(function.Attributes).Any(a => when.Contains(a.Path[^1])))
                    return null;
                if (FieldsOf(mark) is not var (skip, seconds, parallel)) return null;
                found.Add(new TestCase(name, function.Name, function.Throws is not null, skip, seconds ?? timeout, parallel));
            }
        }
        return new TestScan(modules, found);
    }

    /// <summary><c>@Test</c>'s fields where each is written as a literal.</summary>
    private static (string Skip, long? Timeout, bool Parallel)? FieldsOf(AttributeNode mark)
    {
        var skip = "";
        long? timeout = null;
        var parallel = false;
        if (mark.Positional is { } first)
        {
            if (first is not StringLiteralExpr why) return null;
            skip = why.Value;
        }
        foreach (var field in mark.Fields)
        {
            switch (field.Name, field.Value)
            {
                case ("skip", StringLiteralExpr why): skip = why.Value; break;
                case ("timeout", IntLiteralExpr { Suffix: null, Value: <= int.MaxValue } n): timeout = (long)n.Value; break;
                case ("parallel", BoolLiteralExpr b): parallel = b.Value; break;
                default: return null;
            }
        }
        return (skip, timeout, parallel);
    }

    /// <summary>The attributes of a top-level declaration.</summary>
    private static AttributeNode[] AttributesOf(Decl decl) => decl switch
    {
        FunctionDecl f => f.Attributes,
        StructDecl s => s.Attributes,
        ClassDecl c => c.Attributes,
        EnumDecl e => e.Attributes,
        InterfaceDecl i => i.Attributes,
        ExtendDecl x => x.Attributes,
        GlobalBindingDecl g => g.Attributes,
        TypeAliasDecl a => a.Attributes,
        _ => [],
    };

    /// <summary>The names <paramref name="import"/> binds in its module.</summary>
    private static IEnumerable<string> Bound(ImportDecl import)
    {
        return import.Clause switch
        {
            ImportAlias alias => [alias.Alias],
            ImportSelective items => Below(import.Path, items.EffectiveItems()),
            _ => [import.Path[^1]],
        };

        static IEnumerable<string> Below(string[] prefix, IEnumerable<ImportNode> nodes) => nodes.SelectMany(node => node switch
        {
            ImportLeaf leaf => [leaf.BoundName(prefix)],
            ImportSubgroup group => Below([.. prefix, .. group.Path], group.Items),
            _ => (IEnumerable<string>)[],
        });
    }

    /// <summary>The <c>x as y</c> of a module's imports.</summary>
    private static IEnumerable<(string, string)> RenamesOf(Module module)
    {
        return module.Declarations.OfType<ImportDecl>()
            .SelectMany(import => import.Clause is ImportSelective items ? Below(items.EffectiveItems()) : []);

        static IEnumerable<(string, string)> Below(IEnumerable<ImportNode> nodes) => nodes.SelectMany(node => node switch
        {
            ImportLeaf { Alias: { } alias } leaf => [(leaf.ImportedName, alias)],
            ImportSubgroup group => Below(group.Items),
            _ => (IEnumerable<(string, string)>)[],
        });
    }

    /// <summary><paramref name="first"/> and every name one of them is renamed to.</summary>
    private static HashSet<string> Names(IReadOnlyList<(string From, string To)> renames, IEnumerable<string> first)
    {
        var names = new HashSet<string>(first, StringComparer.Ordinal);
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (from, to) in renames)
                if (names.Contains(from)) grown |= names.Add(to);
        }
        return names;
    }

    /// <summary>An attribute, by its last segment.</summary>
    [GeneratedRegex(@"@\s*(?:\w+\s*\.\s*)*(\w+)")]
    private static partial Regex Mark();

    [GeneratedRegex(@"\b(\w+)\s+as\s+(\w+)\b")]
    private static partial Regex Rename();

    [GeneratedRegex(@"^\s*(?:pub\s+|internal\s+|private\s+)?macro\s+(\w+)", RegexOptions.Multiline)]
    private static partial Regex Macro();
}
