using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Lyric.Resolver;
using Xunit;

namespace Lyric.Tests.Resolver;

/// <summary>
/// What the module loader is asked while a compilation follows its imports: a name once,
/// whoever imports it, and what that does not change — the answer given, the diagnostics, a
/// second compilation's own questions.
/// </summary>
public class LoaderAnswerTests
{
    /// <summary>A loader over virtual sources, counting what it is asked by name.</summary>
    private sealed class Asked
    {
        public readonly Dictionary<string, int> Counts = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);
        public readonly SourceManager Sm = new();
        public readonly DiagnosticEngine De;

        public Asked() => De = new DiagnosticEngine(Sm);

        public LoadedModule? Load(string[] path)
        {
            var name = string.Join('.', path);
            Counts[name] = Counts.GetValueOrDefault(name) + 1;
            if (!Files.TryGetValue(name, out var text)) return null;
            var id = Sm.AddVirtual(name + ".lyr", text);
            return new LoadedModule(new Parser(Sm, id, De).ParseModule(), false, DocumentationTable.Empty);
        }

        public Compilation Compile(Func<string[], LoadedModule?> loader, params (string Name, string Source)[] roots)
        {
            var comp = new Compilation(Sm, De) { ModuleLoader = loader };
            foreach (var (name, source) in roots)
            {
                var id = Sm.AddVirtual(name + ".lyr", source);
                comp.AddModule(new Parser(Sm, id, De).ParseModule(), name);
            }
            comp.Resolve();
            return comp;
        }
    }

    [Fact]
    public void A_name_is_asked_once_however_many_modules_import_it()
    {
        var asked = new Asked();
        asked.Files["lib"] = "pub fn a(): int { return 0; } pub fn b(): int { return 1; }";
        var roots = Enumerable.Range(0, 6)
            .Select(i => ($"app{i}", "import lib { a, b }; import ghost { x }; fn main(): int { return 0; }"))
            .ToArray();

        asked.Compile(asked.Load, roots);

        // 'lib.a' and 'lib.b' are asked as modules first, and are items; 'ghost' and 'ghost.x' are nothing
        Assert.Equal(1, asked.Counts["lib.a"]);
        Assert.Equal(1, asked.Counts["lib.b"]);
        Assert.Equal(1, asked.Counts["ghost"]);
        Assert.Equal(1, asked.Counts["ghost.x"]);
        Assert.All(asked.Counts, c => Assert.True(c.Value == 1, $"'{c.Key}' was asked {c.Value} times"));
    }

    [Fact]
    public void A_missing_import_is_reported_at_every_site_not_only_the_first()
    {
        var asked = new Asked();
        var comp = asked.Compile(asked.Load,
            ("one", "import ghost { x }; fn main(): int { return 0; }"),
            ("two", "import ghost { x }; import ghost { y }; fn main(): int { return 0; }"));
        _ = comp;

        var reports = asked.De.Diagnostics.Where(d => d.Code == "LYR-RES0003").ToList();
        Assert.Equal(3, reports.Count);
        Assert.Equal(3, reports.Select(d => (d.Span.File, d.Span.Start)).Distinct().Count());
        Assert.Equal(1, asked.Counts["ghost"]);
    }

    [Fact]
    public void A_second_compilation_asks_again_and_takes_the_answer_it_is_given_then()
    {
        var asked = new Asked();
        var root = ("app", "import lib { a }; fn main(): int { return a(); }");

        // the first compilation finds no 'lib'; a rebuild is another compilation, with its own memory
        asked.Compile(asked.Load, root);
        Assert.Equal(1, asked.Counts["lib"]);
        Assert.Contains(asked.De.Diagnostics, d => d.Code == "LYR-RES0003");

        var second = new Asked();
        second.Files["lib"] = "pub fn a(): int { return 0; }";
        var again = second.Compile(second.Load, root);
        Assert.Equal(1, second.Counts["lib"]);
        Assert.False(second.De.HasErrors);
        Assert.Contains(again.Modules, m => m.FullName == "lib");

        // the same loader, a name it answers differently the second time: a new compilation asks
        var third = new Asked();
        var answers = 0;
        LoadedModule? Flip(string[] path)
        {
            if (string.Join('.', path) != "lib") return null;
            answers++;
            third.Files["lib"] = "pub fn a(): int { return 0; }";
            return answers == 1 ? null : third.Load(path);
        }
        third.Compile(Flip, root);
        Assert.Equal(1, answers);
        var fourth = third.Compile(Flip, ("app2", "import lib { a }; fn main(): int { return a(); }"));
        Assert.Equal(2, answers);
        Assert.Contains(fourth.Modules, m => m.FullName == "lib");
    }

    [Fact]
    public void An_unsaved_buffer_is_found_for_every_importer()
    {
        var root = Path.Combine(Path.GetTempPath(), "lyric-loader-answers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sm = new SourceManager();
            var de = new DiagnosticEngine(sm);
            var overlay = new Dictionary<string, string>
            {
                [Path.GetFullPath(Path.Combine(root, "draft.lyr"))] = "pub fn a(): int { return 0; }",
            };
            var inner = StdlibLoader.ForProject(root, sm, de, overlay);
            var calls = new Dictionary<string, int>(StringComparer.Ordinal);
            LoadedModule? Counting(string[] path)
            {
                var name = string.Join('.', path);
                calls[name] = calls.GetValueOrDefault(name) + 1;
                return inner(path);
            }

            var comp = new Compilation(sm, de) { ModuleLoader = Counting };
            foreach (var name in new[] { "one", "two", "three" })
            {
                var id = sm.AddVirtual(name + ".lyr", "import draft { a }; fn main(): int { return a(); }");
                comp.AddModule(new Parser(sm, id, de).ParseModule(), name);
            }
            comp.Resolve();

            Assert.False(de.HasErrors);
            Assert.Equal(1, calls["draft"]);   // found, and then it is a module of the compilation
            Assert.Equal(1, calls["draft.a"]); // an item, asked once
            Assert.Single(comp.Modules, m => m.FullName == "draft");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void One_name_asked_by_two_importers_has_one_answer_and_names_that_differ_are_not_shared()
    {
        var asked = new Asked();
        asked.Files["a.b"] = "pub fn f(): int { return 0; }";
        asked.Files["q.util"] = "pub fn g(): int { return 0; }";
        asked.Files["a"] = "pub fn h(): int { return 0; }";

        // 'a.b' is an item of 'a' for the first importer and the module itself for the second
        var comp = new Compilation(asked.Sm, asked.De)
        {
            ModuleLoader = asked.Load,
            KnownPackages = new HashSet<string>(StringComparer.Ordinal) { "p", "q", "a" },
        };
        foreach (var (name, source) in new[]
        {
            ("p.m1", "import a { b }; import self.util { g }; fn main(): int { return 0; }"),
            ("q.m2", "import a.b { f }; import self.util { g }; fn main(): int { return f() + g(); }"),
        })
        {
            var id = asked.Sm.AddVirtual(name + ".lyr", source);
            comp.AddModule(new Parser(asked.Sm, id, asked.De).ParseModule(), name);
        }
        comp.Resolve();

        Assert.Equal(1, asked.Counts["a.b"]);
        // 'self.util' is 'p.util' for one and 'q.util' for the other: two names, two answers
        Assert.Equal(1, asked.Counts["p.util"]);
        Assert.Equal(1, asked.Counts["q.util"]);
        Assert.Contains(comp.Modules, m => m.FullName == "q.util");
        Assert.DoesNotContain(comp.Modules, m => m.FullName == "p.util");
        Assert.Contains(comp.Modules, m => m.FullName == "a.b");
    }
}
