using System.Text.Json;
using Lyric.Compiler;
using Lyric.Lsp;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Documents;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

// What the seed refuses to answer for, what it answers the same as a plain query, and the one
// number it exists for: the modules a query does not load.
public sealed partial class PackageSeedTests
{
    // ---------------------------------------------------------------- one std world

    [Fact]
    public void A_std_module_the_packages_snapshot_does_not_hold_is_loaded_into_the_same_world()
    {
        // No module of the package imports std.regex, and nothing the library loads for the prelude
        // does either, so the package's snapshot of the library does not hold it: the buffer's
        // import is the first mention, and the query loads it beside the seed.
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors);

        var nl = (char)10;
        var head = "import app.dep { make };" + nl + "import std.regex { Regex };" + nl;
        var onDep = head + "fn main(): int { let d = make(); return d.$; }" + nl;
        var (plain, seeded) = Both(package, unit, "main", onDep);
        Assert.Contains("twice", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.True(seeded.Loaded >= 1, $"the module the snapshot lacks is loaded ({seeded.Loaded})");
        Assert.True(seeded.Loaded <= 1, $"and the dependency is not ({seeded.Loaded})");

        var onStd = head + "fn main(): int { let r = Regex.new(\"a\"); return r.$; }" + nl;
        (plain, seeded) = Both(package, unit, "main", onStd);
        Assert.Contains("pattern", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));

        var asModule = "import std.regex;" + nl + "import app.dep { make };" + nl + "fn main(): int { return regex.$; }" + nl;
        (plain, seeded) = Both(package, unit, "main", asModule);
        Assert.Contains("Regex", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));

        // nothing is reported about the buffer that a plain query does not report
        var clean = head + "fn main(): int { let d = make(); let r = Regex.new(\"a\") catch { return 0; }; return d.n; }" + nl;
        Assert.Equal(Findings(unit, null, "main", clean), Findings(unit, package.Seed, "main", clean));
    }

    // ---------------------------------------------------------------- options

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(from)) CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private string CopiedStd()
    {
        var copy = Path.Combine(_dir, "std-copy");
        if (!Directory.Exists(copy)) CopyDirectory(Lyric5.Build.Pipeline.StdlibRoot, copy);
        return copy;
    }

    [Fact]
    public void A_seed_is_not_used_for_options_other_than_those_of_its_analysis()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        var query = "import app.dep { make };\nfn main(): int { return make().$; }\n";
        var seed = package.Seed!;

        var overlay = new Dictionary<string, string>(DocumentUri.PathComparer);
        Assert.True(seed.Serves(Options(unit, overlay, seed)), "the options of the analysis itself");

        var tweaks = new (string What, Func<CompilerOptions, CompilerOptions> Change)[]
        {
            ("toolchain version", o => o with { ToolchainVersion = "0.0.1-other" }),
            ("package roots", o => o with { PackageRoots = new Dictionary<string, string>(o.PackageRoots ?? new Dictionary<string, string>()) { ["elsewhere"] = _dir } }),
            ("package dependencies", o => o with { PackageDependencies = new Dictionary<string, IReadOnlySet<string>>(o.PackageDependencies ?? new Dictionary<string, IReadOnlySet<string>>()) { ["elsewhere"] = new HashSet<string>() } }),
            ("build facts", o => o with { Build = o.Build with { Debug = !o.Build.Debug } }),
            ("target", o => o with { Build = o.Build with { Os = o.Build.Os == 1 ? 2 : 1 } }),
            ("std root", o => o with { StdlibRoot = CopiedStd() }),
        };
        foreach (var (what, change) in tweaks)
        {
            Assert.False(seed.Serves(change(Options(unit, overlay, seed))), what);
            var plain = Complete(unit, null, "main", query, null, change);
            var seeded = Complete(unit, seed, "main", query, null, change);
            Assert.True(Labels(plain).Contains("twice"), what + ": " + string.Join(",", Labels(plain).Take(5)));
            Assert.Equal(Shown(plain), Shown(seeded));
            Assert.Equal(plain.Loaded, seeded.Loaded); // the seed was not used: the same modules were read
            Assert.True(seeded.Loaded >= 1, what);
        }
    }

    [Fact]
    public void A_seed_is_not_used_once_a_file_of_its_standard_library_changed()
    {
        var std = CopiedStd();
        CompilerOptions Own(CompilerOptions o) => o with { StdlibRoot = std };
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var unit = Unit();
        var overlay = new Dictionary<string, string>(DocumentUri.PathComparer);
        var scripts = unit.Files.Select(f => ScriptSource.FromDisk(f.File, f.Module)).ToList();
        var package = SourceCompiler.CheckProject(scripts, Own(Options(unit, overlay)));
        Assert.NotNull(package.Seed);
        Assert.True(package.Seed!.Serves(Own(Options(unit, overlay, package.Seed))));

        var query = "import app.dep { make };\nfn main(): int { return make().$; }\n";
        var before = Complete(unit, package.Seed, "main", query, null, Own);
        Assert.Equal(0, before.Loaded);

        File.AppendAllText(Path.Combine(std, "std", "prelude.lyr"), "\n// touched\n");
        Assert.False(package.Seed.Serves(Own(Options(unit, overlay, package.Seed))));

        var plain = Complete(unit, null, "main", query, null, Own);
        var seeded = Complete(unit, package.Seed, "main", query, null, Own);
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(plain.Loaded, seeded.Loaded);
        Assert.True(seeded.Loaded >= 1);
    }

    // ---------------------------------------------------------------- signature help

    private sealed record Help(string Json, int Loaded);

    private Help Signature(PackageUnit unit, PackageSeed? seed, string module, string text)
    {
        var path = Path.Combine(_dir, "src", module + ".lyr");
        var offset = text.IndexOf('$');
        text = text.Remove(offset, 1);
        var overlay = new Dictionary<string, string>(DocumentUri.PathComparer) { [Path.GetFullPath(path)] = text };
        QueryCost? cost = null;
        var help = SignatureHelpProvider.At(path, text, offset, Options(unit, overlay, seed), unit.ModuleOf(path),
            measured: c => cost = c);
        Assert.NotNull(help);
        return new Help(JsonSerializer.Serialize(help), cost?.ModulesLoaded ?? -1);
    }

    private (Help Plain, Help Seeded) SignatureBoth(CompileResult package, PackageUnit unit, string module, string text)
    {
        Assert.NotNull(package.Seed);
        var plain = Signature(unit, null, module, text);
        var seeded = Signature(unit, package.Seed, module, text);
        Assert.Equal(plain.Json, seeded.Json);
        return (plain, seeded);
    }

    [Fact]
    public void Signature_help_for_a_callee_of_a_dependency_is_the_same_and_loads_less()
    {
        Write("dep", Dep + "\npub fn blend(first: int, second: int): int { return first + second; }\n");
        Write("main", "import app.dep { blend };\nfn main(): int { return blend(1, 2); }\n");
        var (package, unit) = Analyse();
        var (plain, seeded) = SignatureBoth(package, unit, "main",
            "import app.dep { blend };\nfn main(): int { return blend(1, $); }\n");
        Assert.Contains("second", plain.Json);
        Assert.True(plain.Loaded >= 1);
        Assert.Equal(0, seeded.Loaded);
    }

    [Fact]
    public void Signature_help_for_a_method_of_an_extend_in_the_buffer_is_the_same()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make, Dep };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        var (plain, seeded) = SignatureBoth(package, unit, "main",
            "import app.dep { make, Dep };\nextend Dep { pub fn scaled(by: int, plus: int): int { return this.n * by + plus; } }\nfn main(): int { return make().scaled(2, $); }\n");
        Assert.Contains("plus", plain.Json);
        Assert.Equal(0, seeded.Loaded);
    }

    [Fact]
    public void Signature_help_for_a_constrained_generic_callee_is_the_same()
    {
        Write("dep", TaggedDep + "\npub fn show<T :: [Tagged]>(value: T, width: int): int { return value.tag() + width; }\nextend Dep :: [Tagged] { fn tag(): int { return 1; } }\n");
        Write("main", "import app.dep { make, show };\nfn main(): int { return show(make(), 3); }\n");
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors, string.Join("\n", package.Diagnostics.SortedSnapshot().Select(d => d.Code + " " + d.Message)));
        var (plain, seeded) = SignatureBoth(package, unit, "main",
            "import app.dep { make, show };\nfn main(): int { return show(make(), $); }\n");
        Assert.Contains("width", plain.Json);
        Assert.Equal(0, seeded.Loaded);
    }

    // ---------------------------------------------------------------- the symbol-keyed tables

    private const string BagDep = Dep + """

        pub interface Bag {
            type Item;
            fn get(): Self.Item;
        }
        pub fn first<B :: [Bag]>(b: B): B.Item { return b.get(); }
        """;

    private static string IntBag => "extend Dep :: [Bag] { type Item = int; fn get(): int { return 1; } }";
    private static string StringBag => "extend Dep :: [Bag] { type Item = string; fn get(): string { return \"s\"; } }";

    [Fact]
    public void A_conformance_an_importer_gives_a_dependency_type_does_not_reach_the_query()
    {
        // Another module that imports this one gives Dep a conformance and an associated type. The
        // query's closure does not hold that module; if any of the tables keyed by the symbol of
        // Dep answered from the package's check, 'first(make())' would be accepted here.
        Write("dep", BagDep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        Write("other", "import app.dep { Dep, Bag };\nimport app.main;\n" + IntBag + "\n");
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors, string.Join("\n", package.Diagnostics.SortedSnapshot().Select(d => d.Code + " " + d.Message)));

        var nl = (char)10;
        var call = "import app.dep { make, first };" + nl + "fn main(): int { let v = first(make()); return 0; }" + nl;
        var plainFindings = Findings(unit, null, "main", call);
        Assert.NotEmpty(plainFindings); // Dep is no Bag here
        Assert.Equal(plainFindings, Findings(unit, package.Seed, "main", call));

        var members = "import app.dep { make, first };" + nl + "fn main(): int { return first(make()).$; }" + nl;
        var (plain, seeded) = Both(package, unit, "main", members);
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.DoesNotContain("bitAnd", Labels(seeded)); // no int members from the other module's Item
    }

    [Fact]
    public void An_associated_type_the_buffer_gives_differs_from_the_one_an_importer_gives()
    {
        Write("dep", BagDep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        Write("other", "import app.dep { Dep, Bag };\nimport app.main;\n" + IntBag + "\n");
        var (package, unit) = Analyse();

        var nl = (char)10;
        var own = "import app.dep { make, first, Dep, Bag };" + nl + StringBag + nl
            + "fn main(): int { return first(make()).$; }" + nl;
        var (plain, seeded) = Both(package, unit, "main", own);
        Assert.Contains("show", Labels(plain)); // a string
        Assert.Equal(Shown(plain), Shown(seeded));

        var ownCall = own.Replace("return first(make()).$;", "let v: string = first(make()); return 0;");
        Assert.Equal(Findings(unit, null, "main", ownCall), Findings(unit, package.Seed, "main", ownCall));
        Assert.Empty(Findings(unit, package.Seed, "main", ownCall));
    }

    [Fact]
    public void A_blanket_conformance_an_importer_writes_does_not_reach_the_query()
    {
        // the block-keyed tables: an answer and a conformance of a block that reaches every type
        // that conforms to Marker, written in a module outside the query's closure
        var nl = (char)10;
        Write("dep", BagDep + nl + "pub interface Marker { fn mark(): int; }" + nl
            + "pub struct Tagged2 :: [Marker] { pub n: int, pub fn mark(): int { return 1; } }" + nl
            + "pub fn makeTagged(): Tagged2 { return Tagged2 { n = 1 }; }" + nl);
        Write("main", "import app.dep { make };" + nl + "fn main(): int { return make().n; }" + nl);
        Write("other", "import app.dep { Marker, Bag };" + nl + "import app.main;" + nl
            + "extend<T :: [Marker]> T :: [Bag] { type Item = int; fn get(): int { return 1; } }" + nl);
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors, string.Join(nl, package.Diagnostics.SortedSnapshot().Select(d => d.Code + " " + d.Message)));

        var members = "import app.dep { makeTagged, first };" + nl + "fn main(): int { return first(makeTagged()).$; }" + nl;
        var (plain, seeded) = Both(package, unit, "main", members);
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.DoesNotContain("bitAnd", Labels(seeded));
        var call = "import app.dep { makeTagged, first };" + nl + "fn main(): int { let v = first(makeTagged()); return 0; }" + nl;
        Assert.NotEmpty(Findings(unit, null, "main", call));
        Assert.Equal(Findings(unit, null, "main", call), Findings(unit, package.Seed, "main", call));
    }

    [Fact]
    public void A_conformance_a_module_of_the_closure_gives_is_seen_as_the_plain_query_sees_it()
    {
        // the same conformance written in a module the buffer imports, from where it does reach it
        Write("dep", BagDep);
        Write("bagged", "import app.dep { Dep, Bag };\n" + IntBag + "\n");
        Write("main", "import app.dep { make };\nimport app.bagged;\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        Assert.False(package.Diagnostics.HasErrors, string.Join("\n", package.Diagnostics.SortedSnapshot().Select(d => d.Code + " " + d.Message)));

        var nl = (char)10;
        var members = "import app.dep { make, first };" + nl + "import app.bagged;" + nl + "fn main(): int { return first(make()).$; }" + nl;
        var (plain, seeded) = Both(package, unit, "main", members);
        Assert.Contains("bitAnd", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(0, seeded.Loaded);
    }

    // ---------------------------------------------------------------- the service

    private sealed class Rig : IDisposable
    {
        public readonly DocumentStore Documents = new();
        public readonly AnalysisService Service;

        public Rig() => Service = new AnalysisService(Documents,
            (_, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask, TimeSpan.Zero);

        public OpenDocument Open(string path, string text) =>
            Documents.Set(DocumentUri.FromFilePath(path), 1, text)!;

        public Task AnalyseAsync(OpenDocument document) => Service.AnalyzeAsync(document, CancellationToken.None);

        public void Dispose() => Service.Dispose();
    }

    private string MainPath => Path.Combine(_dir, "src", "main.lyr");
    private string ManifestPath => Path.Combine(_dir, "lyric.toml");
    private string LockPath => Path.Combine(_dir, "lyric.lock");

    private async Task<(Rig Rig, PackageUnit Unit, OpenDocument Main, PackageSeed Seed)> SeededAsync()
    {
        Write("dep", Dep);
        var text = "import app.dep { make };\nfn main(): int { return make().n; }\n";
        Write("main", text);
        var rig = new Rig();
        var main = rig.Open(MainPath, text);
        await rig.AnalyseAsync(main);
        var unit = Unit();
        var seed = rig.Service.SeedFor(unit);
        Assert.NotNull(seed);
        return (rig, unit, main, seed!);
    }

    [Fact]
    public async Task A_package_analysis_leaves_a_seed_that_a_changed_manifest_withdraws()
    {
        var (rig, unit, _, seed) = await SeededAsync();
        using var _ = rig;
        Assert.Same(seed, rig.Service.SeedFor(unit));

        File.SetLastWriteTimeUtc(ManifestPath, File.GetLastWriteTimeUtc(ManifestPath).AddMinutes(1));
        Assert.Null(rig.Service.SeedFor(unit));
    }

    [Fact]
    public async Task A_changed_lock_withdraws_the_seed()
    {
        var (rig, unit, _, seed) = await SeededAsync();
        using var _ = rig;
        Assert.Same(seed, rig.Service.SeedFor(unit));

        File.WriteAllText(LockPath, "# a lock that was not there\n");
        Assert.Null(rig.Service.SeedFor(unit));
    }

    [Fact]
    public async Task A_unit_whose_manifest_is_refused_loses_its_seed_for_good()
    {
        var (rig, unit, main, seed) = await SeededAsync();
        using var _ = rig;
        var good = File.ReadAllText(ManifestPath);
        var written = File.GetLastWriteTimeUtc(ManifestPath);

        File.WriteAllText(ManifestPath, "[package\nname = \n");
        await rig.AnalyseAsync(main); // the lookup finds the refusal and the unit is gone

        // the manifest as it was, to the stamp: only the seed's removal can answer no now
        File.WriteAllText(ManifestPath, good);
        File.SetLastWriteTimeUtc(ManifestPath, written);
        Assert.Null(rig.Service.SeedFor(unit));
    }

    [Fact]
    public async Task A_unit_that_is_removed_loses_its_seed()
    {
        var (rig, unit, _, seed) = await SeededAsync();
        using var _ = rig;
        var good = File.ReadAllText(ManifestPath);
        var written = File.GetLastWriteTimeUtc(ManifestPath);

        File.Delete(ManifestPath);
        rig.Service.ChangedOnDisk(ManifestPath);
        File.WriteAllText(ManifestPath, good);
        File.SetLastWriteTimeUtc(ManifestPath, written);
        Assert.Null(rig.Service.SeedFor(unit));
    }

    [Fact]
    public async Task An_analysis_that_ends_without_a_model_does_not_replace_a_good_seed()
    {
        var (rig, unit, main, seed) = await SeededAsync();
        using var _ = rig;

        // a root that does not parse at all
        var broken = rig.Documents.Set(main.Uri, 2, "import app.dep { make\nfn main( { return ((( ;\n")!;
        await rig.AnalyseAsync(broken);

        var held = rig.Service.SeedFor(unit);
        Assert.NotNull(held);
        // whether the compiler still made a model of the broken text or not, a query is answered
        // from a seed that has the dependency
        var query = "import app.dep { make };\nfn main(): int { return make().$; }\n";
        var answer = Complete(unit, held, "main", query);
        Assert.Equal(0, answer.Loaded);
        Assert.Contains("twice", Labels(answer));
    }

    // ---------------------------------------------------------------- over the wire

    [Fact]
    public async Task A_completion_in_a_package_module_loads_no_unchanged_module_and_the_seed_has_a_phase()
    {
        Write("dep", Dep);
        var text = "import app.dep { make };\nfn main(): int {\n    let d = make();\n    return d.n;\n}\n";
        Write("main", text);
        var uri = DocumentUri.FromFilePath(MainPath);

        await using var harness = new ServerHarness();
        await harness.InitializeAsync();
        await harness.NotifyAsync(LspMethods.DidOpen, JsonSerializer.Serialize(new
        {
            textDocument = new { uri, languageId = "lyric", version = 1, text },
        }));
        await harness.ReceiveNotificationAsync(LspMethods.PublishDiagnostics);

        var id = await harness.RequestAsync(LspMethods.Completion, JsonSerializer.Serialize(new
        {
            textDocument = new { uri },
            position = new { line = 3, character = 13 },
        }));
        var response = await harness.ReceiveResponseAsync(id);
        Assert.Contains("twice", response.GetProperty("result").GetRawText());

        var statusId = await harness.RequestAsync(LspMethods.ServerStatus, "{}");
        var status = (await harness.ReceiveResponseAsync(statusId)).GetProperty("result");
        Assert.Equal(0, status.GetProperty("lastCompletionModulesLoaded").GetInt32());
        var seedPhase = status.GetProperty("completionPhases").GetProperty("seed");
        Assert.True(seedPhase.GetProperty("p95Ms").GetDouble() > 0, "the seed's own work is shown under its own phase");
        Assert.True(status.GetProperty("completionPhases").GetProperty("load").GetProperty("p95Ms").GetDouble() >= 0);
    }
}
