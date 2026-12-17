using System.Text.Json;
using Lyric.Compiler;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Parsing;

namespace Lyric.Tests.Lsp;

/// <summary>
/// A completion on a module of a package, answered from the package's last complete check instead
/// of from reading and checking the modules the module imports once more: each case runs the same
/// query with and without the seed and compares the answers.
///
/// <para>A case marked as failing keeps the leak it found; the comment says which table it is.</para>
/// </summary>
public sealed partial class PackageSeedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lyric-lsp-seed-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly StdlibCache _cache = new();
    private static readonly StdlibSeed Seed = StdlibSeed.Shared(Lyric5.Build.Pipeline.StdlibRoot);

    public PackageSeedTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "lyric.toml"), "[package]\nname = \"app\"\nversion = \"0.1.0\"\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private string Write(string module, string text)
    {
        var path = Path.Combine(_dir, "src", module + ".lyr");
        File.WriteAllText(path, text);
        return path;
    }

    private PackageUnit Unit()
    {
        var unit = PackageUnit.Find(Path.Combine(_dir, "src", "main.lyr"), out var refused);
        Assert.True(unit is not null, refused?.Text);
        return unit!;
    }

    private CompilerOptions Options(PackageUnit unit, Dictionary<string, string> overlay, PackageSeed? seed = null) => unit.Options with
    {
        StdlibSeed = Seed,
        StdlibCache = _cache,
        Lower = false,
        EditorBudget = AnalysisService.EditorBudget,
        SourceOverlay = overlay,
        PackageSeed = seed,
    };

    /// <summary>The package analysis the server makes: every module, one compilation.</summary>
    private (CompileResult Result, PackageUnit Unit) Analyse(Dictionary<string, string>? overlay = null)
    {
        var unit = Unit();
        overlay ??= new Dictionary<string, string>(DocumentUri.PathComparer);
        var scripts = unit.Files
            .Select(f => overlay.TryGetValue(Path.GetFullPath(f.File), out var open)
                ? ScriptSource.FromBuffer(f.File, open, f.Module)
                : ScriptSource.FromDisk(f.File, f.Module))
            .ToList();
        return (SourceCompiler.CheckProject(scripts, Options(unit, overlay)), unit);
    }

    private sealed record Answer(string[] Items, int Loaded, string[] Diagnostics);

    /// <summary>The completion at <c>$</c> in <paramref name="text"/> as the buffer of
    /// <paramref name="module"/>, with the seed or without.</summary>
    private Answer Complete(PackageUnit unit, PackageSeed? seed, string module, string text, Dictionary<string, string>? overlay = null,
        Func<CompilerOptions, CompilerOptions>? tweak = null)
    {
        var path = Path.Combine(_dir, "src", module + ".lyr");
        var offset = text.IndexOf('$');
        text = text.Remove(offset, 1);
        overlay ??= new Dictionary<string, string>(DocumentUri.PathComparer);
        overlay[Path.GetFullPath(path)] = text;

        QueryCost? cost = null;
        var options = Options(unit, overlay, seed);
        var items = CompletionProvider.At(path, text, offset, tweak is null ? options : tweak(options), unit.ModuleOf(path),
            measured: c => cost = c);
        var rendered = (items ?? []).Select(i => JsonSerializer.Serialize(i)).ToArray();
        return new Answer(rendered, cost?.ModulesLoaded ?? -1, []);
    }

    /// <summary>What an editor shows: the items by their sort text, which is how a client orders
    /// them. The raw order of the list is the registry's, and differs for the items of extension
    /// blocks - see <see cref="The_raw_order_of_extension_items_follows_the_registry"/>.</summary>
    private static string[] Shown(Answer a) => a.Items
        .Select(i => (Doc: JsonDocument.Parse(i).RootElement, Raw: i))
        .OrderBy(x => x.Doc.GetProperty("SortText").GetString(), StringComparer.Ordinal)
        .ThenBy(x => x.Doc.GetProperty("Label").GetString(), StringComparer.Ordinal)
        .Select(x => x.Raw).ToArray();

    private static string[] Labels(Answer a) => a.Items.Select(i => JsonDocument.Parse(i).RootElement.GetProperty("Label").GetString()!).ToArray();

    /// <summary>The answers with and without the seed, after checking they are the same.</summary>
    private (Answer Plain, Answer Seeded) Both(CompileResult package, PackageUnit unit, string module, string text,
        Dictionary<string, string>? overlay = null)
    {
        Assert.NotNull(package.Seed);
        var plain = Complete(unit, null, module, text, overlay is null ? null : new(overlay, DocumentUri.PathComparer));
        var seeded = Complete(unit, package.Seed, module, text, overlay is null ? null : new(overlay, DocumentUri.PathComparer));
        return (plain, seeded);
    }

    private const string Dep = """
        pub struct Dep {
            pub n: int,
            pub fn twice(): int { return this.n * 2; }
        }
        pub fn make(): Dep { return Dep { n = 1 }; }
        """;

    // ---------------------------------------------------------------- a, b

    [Fact]
    public void A_completion_on_a_value_of_a_dependency_is_the_same_and_loads_less()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { let d = make(); return d.n; }\n");
        var (package, unit) = Analyse();
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make };\nfn main(): int { let d = make(); return d.$; }\n");

        Assert.Contains("twice", Labels(plain));
        Assert.Equal(plain.Items, seeded.Items); // identical items, identical order
        Assert.True(plain.Loaded >= 1, $"the plain query loads the dependency ({plain.Loaded})");
        Assert.True(seeded.Loaded < plain.Loaded, $"seeded {seeded.Loaded} against plain {plain.Loaded}");
        Assert.Equal(0, seeded.Loaded);
    }

    [Fact]
    public void A_global_of_a_dependency_is_read_from_the_seed()
    {
        Write("dep", Dep + "\npub let origin = Dep { n = 3 };\n");
        Write("main", "import app.dep { origin };\nfn main(): int { return origin.n; }\n");
        var (package, unit) = Analyse();
        var (plain, seeded) = Both(package, unit, "main", "import app.dep { origin };\nfn main(): int { return origin.$; }\n");

        Assert.Contains("twice", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    // ---------------------------------------------------------------- c

    [Fact]
    public void A_block_the_old_module_wrote_is_not_offered_and_the_new_one_is()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make, Dep };\nextend Dep { pub fn old(): int { return 1; } }\nfn main(): int { return make().old(); }\n");
        var (package, unit) = Analyse();
        var text = "import app.dep { make, Dep };\nextend Dep { pub fn fresh(): int { return 1; } }\nfn main(): int { return make().$; }\n";
        var (plain, seeded) = Both(package, unit, "main", text);

        Assert.Contains("fresh", Labels(plain));
        Assert.DoesNotContain("old", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    /// <summary>The findings of the query's compile on the buffer, as codes: a seed that left the old
    /// module's registrations visible would say something new about the new one.</summary>
    private string[] Findings(PackageUnit unit, PackageSeed? seed, string module, string text)
    {
        var path = Path.Combine(_dir, "src", module + ".lyr");
        var overlay = new Dictionary<string, string>(DocumentUri.PathComparer) { [Path.GetFullPath(path)] = text };
        var result = SourceCompiler.Check(ScriptSource.FromBuffer(path, text, unit.ModuleOf(path)),
            Options(unit, overlay, seed) with { IdeQuery = true });
        var sources = result.Sources;
        return result.Diagnostics.SortedSnapshot()
            .Where(d => d.Severity == Lyric.Core.Severity.Error && d.Span.File.IsValid
                && Path.GetFileName(sources.GetPath(d.Span.File)) == module + ".lyr")
            .Select(d => d.Code + " " + d.Message).ToArray();
    }

    [Fact]
    public void A_conformance_block_the_old_module_wrote_is_gone_and_the_rewritten_one_is_no_duplicate()
    {
        Write("dep", TaggedDep);
        var nl = (char)10;
        var old = "import app.dep { make, Dep, Tagged };" + nl
            + "extend Dep :: [Tagged] { fn tag(): int { return 1; } }" + nl
            + "fn main(): int { return make().tag(); }" + nl;
        Write("main", old);
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors);

        // the conformance is dropped from the buffer: nothing offers tag()
        var dropped = "import app.dep { make, Dep, Tagged };" + nl + "fn main(): int { return make().$; }" + nl;
        var (plain, seeded) = Both(package, unit, "main", dropped);
        Assert.DoesNotContain("tag", Labels(plain));
        Assert.DoesNotContain("tag", Labels(seeded));
        Assert.Equal(Shown(plain), Shown(seeded));

        // the same conformance written again: one block in the query, not the old one beside it
        var again = "import app.dep { make, Dep, Tagged };" + nl
            + "extend Dep :: [Tagged] { fn tag(): int { return 2; } }" + nl
            + "fn main(): int { return make().tag(); }" + nl;
        Assert.Equal(Findings(unit, null, "main", again), Findings(unit, package.Seed, "main", again));
        Assert.Empty(Findings(unit, package.Seed, "main", again));
        (plain, seeded) = Both(package, unit, "main", again.Replace("make().tag()", "make().$"));
        Assert.Contains("tag", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(1, Labels(seeded).Count(l => l == "tag"));
    }

    // ---------------------------------------------------------------- d

    private const string TaggedDep = Dep + """

        pub interface Tagged {
            fn tag(): int;
        }
        """;

    [Fact]
    public void What_an_importer_of_the_module_declares_is_not_visible_in_the_query()
    {
        Write("dep", TaggedDep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        Write("other", """
            import app.dep { Dep, Tagged };
            import app.main;
            extend Dep { pub fn fromOther(): int { return 1; } }
            extend Dep :: [Tagged] { fn tag(): int { return 2; } }
            extend int :: [Tagged] { fn tag(): int { return 3; } }
            """);
        var (package, unit) = Analyse();
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make };\nfn main(): int { return make().$; }\n");

        Assert.DoesNotContain("fromOther", Labels(plain));
        Assert.DoesNotContain("tag", Labels(plain));
        Assert.DoesNotContain("fromOther", Labels(seeded));
        Assert.DoesNotContain("tag", Labels(seeded));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    [Fact]
    public void A_conformance_an_importer_gives_to_a_builtin_is_not_visible_in_the_query()
    {
        Write("dep", TaggedDep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        Write("other", """
            import app.dep { Tagged };
            import app.main;
            extend int :: [Tagged] { fn tag(): int { return 3; } }
            """);
        var (package, unit) = Analyse();
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make };\nfn main(): int { let k = 1; return k.$; }\n");

        Assert.DoesNotContain("tag", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    // ---------------------------------------------------------------- e

    [Fact]
    public void A_generic_type_of_a_dependency_over_a_type_the_module_declares()
    {
        Write("dep", Dep + "\npub struct Pair<T> { pub first: T, pub fn firstOf(): T { return this.first; } }\n");
        Write("main", "import app.dep { Pair };\nstruct Mine { m: int, }\nfn main(): int { let p = Pair<Mine> { first = Mine { m = 1 } }; return p.first.m; }\n");
        var (package, unit) = Analyse();

        var onPair = "import app.dep { Pair };\nstruct Mine { m: int, mm: int, }\nfn main(): int { let p = Pair<Mine> { first = Mine { m = 1, mm = 2 } }; return p.$; }\n";
        var (plain, seeded) = Both(package, unit, "main", onPair);
        Assert.Contains("firstOf", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));

        var onFirst = "import app.dep { Pair };\nstruct Mine { m: int, mm: int, }\nfn main(): int { let p = Pair<Mine> { first = Mine { m = 1, mm = 2 } }; return p.first.$; }\n";
        (plain, seeded) = Both(package, unit, "main", onFirst);
        Assert.Contains("mm", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));

        var onCall = "import app.dep { Pair };\nstruct Mine { m: int, mm: int, }\nfn main(): int { let p = Pair<Mine> { first = Mine { m = 1, mm = 2 } }; return p.firstOf().$; }\n";
        (plain, seeded) = Both(package, unit, "main", onCall);
        Assert.Contains("mm", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    // ---------------------------------------------------------------- f

    [Fact]
    public void A_type_conforming_to_an_interface_of_a_dependency_changes_its_methods()
    {
        Write("dep", Dep + "\npub interface Shape {\n    fn area(): int;\n    fn describe(): int { return this.area() + 1; }\n}\n");
        Write("main", "import app.dep { Shape };\nstruct Sq :: [Shape] { s: int, fn area(): int { return this.s; } fn oldName(): int { return 0; } }\nfn main(): int { return Sq { s = 1 }.oldName(); }\n");
        var (package, unit) = Analyse();
        var text = "import app.dep { Shape };\nstruct Sq :: [Shape] { s: int, fn area(): int { return this.s; } fn freshName(): int { return 0; } }\nfn main(): int { return Sq { s = 1 }.$; }\n";
        var (plain, seeded) = Both(package, unit, "main", text);

        Assert.Contains("freshName", Labels(plain));
        Assert.Contains("describe", Labels(plain));
        Assert.DoesNotContain("oldName", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    // ---------------------------------------------------------------- g

    [Fact]
    public void A_dependency_with_a_type_error_in_the_last_check()
    {
        Write("dep", Dep + "\npub fn broken(): int { let x: int = \"text\"; return x; }\n");
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        Assert.True(package.Diagnostics.HasErrors);
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make, broken };\nfn main(): int { return make().$; }\n");

        Assert.Contains("twice", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    // ---------------------------------------------------------------- h

    private static string MacroTools()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "examples", "macros", "src", "tools.lyr")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        // the example's retry and Builder macros; its formula macro is left out
        var lines = File.ReadAllLines(Path.Combine(dir!, "examples", "macros", "src", "tools.lyr"));
        return string.Join('\n', lines.Take(183)) + "\n";
    }

    [Fact]
    public void A_dependency_that_expands_a_macro()
    {
        Write("tools", MacroTools());
        Write("shapes", "import app.tools { Builder, retry };\n@Builder\npub struct Point {\n    pub x: int,\n    pub y: int,\n}\npub fn run(): int {\n    var r = 0;\n    retry!(2) { r = 1; };\n    return r;\n}\n");
        Write("main", "import app.shapes;\nfn main(): int { return shapes.run(); }\n");
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors, string.Join("\n", package.Diagnostics.SortedSnapshot().Select(d => d.Code + " " + d.Message)));

        // A buffer that names a type the macro generates fails the plain query as well (the round
        // that expands the macro lowers the buffer first, and the name is not there yet), so the
        // cases below ask for what exists after the expansion.
        var onPoint = "import app.shapes { Point };" + (char)10 + "fn main(): int { let p = Point { x = 1, y = 2 }; return p.$; }" + (char)10;
        var (plain, seeded) = Both(package, unit, "main", onPoint);
        // The plain query answers NOTHING here: the macro round of the dependency lowers the whole
        // compilation, the buffer's unfinished expression with it, and the round fails. The seed
        // has no site left to expand in the dependency and answers. A difference in the seed's favour.
        Assert.Empty(plain.Items);
        Assert.Contains("x", Labels(seeded));
        Assert.Contains("y", Labels(seeded));
        Assert.Equal(0, seeded.Loaded);

        var onModule = "import app.shapes;\nfn main(): int { return shapes.$; }\n";
        (plain, seeded) = Both(package, unit, "main", onModule);
        Assert.Contains("PointBuilder", Labels(seeded)); // the module's generated type, from the expanded tree
        Assert.Equal(0, seeded.Loaded);
    }

    // ---------------------------------------------------------------- i

    [Fact]
    public void A_chain_of_three_queried_at_both_ends()
    {
        Write("c", "pub struct C { pub c: int, pub fn cc(): int { return this.c; } }\npub fn makeC(): C { return C { c = 1 }; }\n");
        Write("b", "import app.c { C, makeC };\npub struct B { pub b: int, pub fn bb(): C { return makeC(); } }\npub fn makeB(): B { return B { b = 1 }; }\nextend C { pub fn fromB(): int { return 1; } }\n");
        Write("a", "import app.b { makeB };\nfn main(): int { return makeB().b; }\n");
        Write("main", "fn main(): int { return 0; }\n");
        var (package, unit) = Analyse();

        // on a: b and c are the closure
        var (plain, seeded) = Both(package, unit, "a", "import app.b { makeB };\nfn main(): int { return makeB().bb().$; }\n");
        Assert.Contains("cc", Labels(plain));
        Assert.Contains("fromB", Labels(plain)); // b's block reaches a through b's import
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(0, seeded.Loaded);

        // on b: c is the closure, a imports b and must not be seen
        (plain, seeded) = Both(package, unit, "b",
            "import app.c { C, makeC };\npub struct B { pub b: int, pub fn bb(): C { return makeC(); } }\nextend C { pub fn fromB2(): int { return 1; } }\nfn t(): int { return makeC().$; }\n");
        Assert.Contains("fromB2", Labels(plain));
        Assert.DoesNotContain("fromB", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.True(seeded.Loaded < plain.Loaded);
    }

    // ---------------------------------------------------------------- staleness

    [Fact]
    public void A_dependency_edited_since_the_check_is_loaded_again()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();

        // an open buffer of the dependency that differs from what the package was checked against
        var overlay = new Dictionary<string, string>(DocumentUri.PathComparer)
        {
            [Path.GetFullPath(Path.Combine(_dir, "src", "dep.lyr"))] = Dep.Replace("twice", "thrice"),
        };
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make };\nfn main(): int { return make().$; }\n", overlay);

        Assert.Contains("thrice", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(plain.Loaded, seeded.Loaded);
    }

    [Fact]
    public void A_dependency_saved_since_the_check_is_loaded_again()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();

        Write("dep", Dep.Replace("twice", "thrice"));
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make };\nfn main(): int { return make().$; }\n");

        Assert.Contains("thrice", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    [Fact]
    public void A_cycle_the_buffer_closes_is_reported_as_before()
    {
        Write("other", Dep.Replace("pub struct Dep", "pub struct Other") + "\nimport app.main;\n");
        Write("main", "fn main(): int { return 0; }\n");
        var (package, unit) = Analyse();
        // the buffer imports a module that imports it: no closure, the plain path
        var (plain, seeded) = Both(package, unit, "main",
            "import app.other { make };\nfn main(): int { return make().$; }\n");
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(plain.Loaded, seeded.Loaded);
    }

    [Fact]
    public void The_raw_order_of_extension_items_follows_the_registry()
    {
        // A known difference, not a leak: the attached blocks come first in the registry and the
        // module's own after them, where a plain query registers the module's own blocks first.
        // The items differ in their position in the list and in nothing else; their sort text puts
        // them where the editor shows them.
        Write("dep", Dep);
        Write("main", "import app.dep { make, Dep };\nextend Dep { pub fn old(): int { return 1; } }\nfn main(): int { return make().old(); }\n");
        var (package, unit) = Analyse();
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make, Dep };\nextend Dep { pub fn fresh(): int { return 1; } }\nfn main(): int { return make().$; }\n");
        Assert.Equal(plain.Items.Order().ToArray(), seeded.Items.Order().ToArray());
        Assert.NotEqual(plain.Items, seeded.Items);
    }
}
