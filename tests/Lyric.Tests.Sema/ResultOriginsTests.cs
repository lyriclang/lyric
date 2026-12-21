using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Lyric.Sema;

namespace Lyric.Tests.Sema;

/// <summary>
/// Every entry of the program's tables knows the module whose check wrote it, and the
/// origins add up to the table. Nothing reads the origins yet, so nothing else changes.
/// </summary>
public class ResultOriginsTests
{
    private static (TypeResult Types, Compilation Comp, DiagnosticEngine De) Program()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de);
        comp.AddModule(new Parser(sm, sm.AddVirtual("base.lyr", """
            pub interface Show { fn show(): int; fn twice(): int { return this.show() + this.show(); } }
            pub interface Container { type Item; fn first(): Self.Item; }
            pub struct Plain { pub x: int }
            pub let baseK: int = comptime (1 + 2);
            """), de).ParseModule(), "base");
        comp.AddModule(new Parser(sm, sm.AddVirtual("ext.lyr", """
            import base;
            extend base.Plain :: base.Show & base.Container {
                type Item = int;
                fn show(): int { return this.x; }
                fn first(): int { return this.x; }
            }
            pub let extK: int = comptime (4 + 5);
            """), de).ParseModule(), "ext");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", """
            import base;
            import ext;
            struct Own :: [base.Show] { v: int, fn show(): int { return this.v; } }
            struct Pair<T> { a: T, b: T }
            extend Pair<int> :: [base.Show] { fn show(): int { return this.a + this.b; } }
            fn firstOf<T :: [base.Container]>(c: T): T.Item { return c.first(); }
            fn main(): void { let k = comptime 4; }
            """), de).ParseModule());
        var binding = comp.Resolve();
        var types = new TypeChecker(comp, binding, de).Check();
        return (types, comp, de);
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    /// <summary>The same, over the standard library: its derived and meta-default conformances, its blocks and sites.</summary>
    private static (TypeResult Types, Compilation Comp, DiagnosticEngine De, SourceManager Sm) WithStd()
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var comp = new Compilation(sm, de) { ModuleLoader = StdlibLoader.ForRoot(Path.Combine(RepoRoot(), "stdlib5"), sm, de) };
        // a default that walks the fields of Self, taken by a type of another module: parsed again for it, its nodes
        // stand in this module's file and are the other module's
        comp.AddModule(new Parser(sm, sm.AddVirtual("shapes.lyr", """
            import std.meta { fields };
            pub interface Countable {
                fn count(): int { var n = 0; comptime for (f in fields<Self>()) { let _ = this.[f]; n += 1; } return n; }
            }
            """), de).ParseModule(), "shapes");
        comp.AddModule(new Parser(sm, sm.AddVirtual("main.lyr", """
            import std.meta { fields };
            import shapes;
            struct Two :: shapes.Countable { a: int, b: int }
            struct Box :: Debug { x: int, y: string }
            struct Pair<T> :: [Debug] { a: T, b: T }
            @Layout(C) pub struct Pt { pub x: int32, pub y: int32 }
            @Export pub fn norm(p: Pt): int32 { return p.x + p.y; }
            fn main(): void { let k = comptime 4; }
            """), de).ParseModule());
        var binding = comp.Resolve();
        var types = new TypeChecker(comp, binding, de).Check();
        return (types, comp, de, sm);
    }

    [Fact]
    public void Every_entry_of_a_program_table_has_the_module_that_wrote_it_over_the_standard_library()
    {
        var (types, comp, de, _) = WithStd();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Where(d => d.Severity == Severity.Error)));
        var modules = comp.Modules.Select(m => m.FullName).ToHashSet();
        var report = types.OriginReport();
        var problems = new List<string>();
        foreach (var (table, (entries, origins)) in report.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entries != origins.Count) problems.Add($"{table}: {entries} entries, {origins.Count} origins");
            var unknown = origins.Where(o => !modules.Contains(o)).Distinct().Select(o => o.Length == 0 ? "(none)" : o).ToList();
            if (unknown.Count > 0) problems.Add($"{table}: origin {string.Join(", ", unknown)}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        // the tables the program must have made entries in, or the test says nothing about them
        foreach (var table in new[] { "ComptimeSites", "Exports", "CHeaderTypes", "ReparsedRoots", "_assocAnswers", "_blockAnswers",
                     "_blockConformances", "_conformanceImpls", "_expansions", "_witnessArguments", "_inheritedDefaults",
                     "_askedInterfaces", "_exportSymbols", "_headerTypes" })
            Assert.True(report[table].Entries > 0, $"the program made no entry in {table}");
        Assert.Contains("main", report["Exports"].Origins);
        Assert.Equal(["main", "std.core"], report["ComptimeSites"].Origins.Where(o => o is "main" or "std.core").Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Every_entry_of_a_program_table_has_the_module_that_wrote_it()
    {
        var (types, comp, de) = Program();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics));
        var modules = comp.Modules.Select(m => m.FullName).ToHashSet();
        var problems = new List<string>();
        foreach (var (table, (entries, origins)) in types.OriginReport().OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (entries != origins.Count) problems.Add($"{table}: {entries} entries, {origins.Count} origins");
            var unknown = origins.Where(o => !modules.Contains(o)).Distinct().Select(o => o.Length == 0 ? "(none)" : o).ToList();
            if (unknown.Count > 0) problems.Add($"{table}: origin {string.Join(", ", unknown)}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void The_sum_over_the_modules_is_the_whole_table()
    {
        var (types, _, _) = Program();
        foreach (var (table, (entries, origins)) in types.OriginReport())
            Assert.Equal(entries, origins.GroupBy(o => o).Sum(g => g.Count()));
    }

    [Fact]
    public void The_sites_of_every_module_are_there_under_their_own_name()
    {
        var (types, _, _) = Program();
        var sites = types.OriginReport()["ComptimeSites"].Origins;
        Assert.Equal(["base", "ext", "main"], sites.Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>The module a node of the program belongs to, by the file it is written in; a body parsed again for a conformer
    /// is in the file of the module that declared the default, so it is a finding when it is asked for the asker.</summary>
    private static string? FileOwner(SourceManager sm, Dictionary<FileId, string> files, object? key, out Node? node)
    {
        node = key switch
        {
            Node n => n,
            Symbol { Declaration: { } d } => d,
            System.Runtime.CompilerServices.ITuple t => Enumerable.Range(0, t.Length).Select(i => t[i]).OfType<Node>().FirstOrDefault(),
            _ => null,
        };
        if (node is null) return null;
        var file = node.Span.File;
        // a file made for a derived block or a macro: the module is the one of the text it was made from
        for (var hops = 0; hops < 8 && sm.OriginOf(file) is { } made; hops++) file = made.At.File;
        return files.TryGetValue(file, out var module) ? module : "(other file)";
    }

    [Fact]
    public void Every_node_keyed_table_splits_into_the_modules_by_file_and_by_asker()
    {
        var (types, comp, _, sm) = WithStd();
        var files = comp.Modules.ToDictionary(m => comp.AstOf(m).Span.File, m => m.FullName);
        // a body parsed again for a conformer is in the file of the module that declared the default,
        // but it was made, and is checked, by the module that asked: that one is its origin
        var made = new Dictionary<Node, string>(ReferenceEqualityComparer.Instance);
        var rootOrigins = types.OriginReport()["ReparsedRoots"].Origins;
        for (var i = 0; i < types.ReparsedRoots.Count; i++)
        {
            var stack = new Stack<Node>([types.ReparsedRoots[i]]);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (!made.TryAdd(n, rootOrigins[i])) continue;
                foreach (var child in AstChildren.Of(n)) stack.Push(child);
            }
        }
        var moved = new List<string>();
        var report = new List<string>();
        foreach (var row in CheckerTables.All.Where(r => r.Owner == "TypeResult" && r.Class == TableClass.Module))
        {
            var field = typeof(TypeResult).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .FirstOrDefault(f => f.Name == row.Name || f.Name == $"<{row.Name}>k__BackingField");
            if (field?.GetValue(types) is not System.Collections.IEnumerable entries) continue;
            var buckets = new Dictionary<string, int>(StringComparer.Ordinal);
            var total = 0;
            foreach (var entry in entries)
            {
                total++;
                var key = entry?.GetType() is { IsGenericType: true } t && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)
                    ? t.GetProperty("Key")!.GetValue(entry) : entry;
                var owner = FileOwner(sm, files, key, out var at) ?? "(no file)";
                if (at is not null && made.TryGetValue(at, out var asker) && asker != owner)
                {
                    moved.Add($"{row.Name}: file {owner}, made by {asker}");
                    owner = asker;
                }
                buckets[owner] = buckets.GetValueOrDefault(owner) + 1;
            }
            if (total > 0) report.Add($"{row.Name}: {total} [{string.Join(", ", buckets.OrderByDescending(b => b.Value).Take(5).Select(b => $"{b.Key}x{b.Value}"))}]");
        }
        // the tables kept by module: each entry lies in the container of its owner, the asker for a body parsed again
        foreach (var (module, entries) in ResultContainers.Of(types))
            foreach (var (table, node) in entries)
            {
                var file = FileOwner(sm, files, node, out _);
                var owner = made.TryGetValue(node, out var asked) ? asked : file;
                Assert.True(owner == module, $"{table}: a node of {owner} is in the container of {module}");
                if (made.ContainsKey(node) && file != owner) moved.Add($"_containers: {owner}");
            }
        Assert.True(!report.Any(r => r.Contains("(other file)") || r.Contains("(no file)")), string.Join("\n", report));
        // What was known from the code and this counts: the nodes of an expansion are in the declaring module's file and
        // belong to the asker. Only these tables hold such nodes; a table that starts to must be looked at.
        Assert.NotEmpty(moved);
        Assert.Contains("_containers: main", moved);
        Assert.Subset(new HashSet<string> { "_containers", "_metaFrom", "_metaSites", "_metaRounds", "_decidedIfs" },
            moved.Select(m => m[..m.IndexOf(':')]).ToHashSet());
    }
}
