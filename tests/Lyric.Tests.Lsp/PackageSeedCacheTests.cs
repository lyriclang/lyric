using Lyric.Compiler;
using Lyric.Lsp.Documents;

namespace Lyric.Tests.Lsp;

// What a seed keeps from one query for the next, and that each of it is worked out again when what
// it was worked out from changes.
public sealed partial class PackageSeedTests
{
    private const string Query = "import app.dep { make };\nfn main(): int { return make().$; }\n";

    [Fact]
    public void A_second_query_with_the_same_seed_and_imports_walks_nothing_and_asks_no_disk()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        var seed = package.Seed!;
        Assert.Equal(0, seed.ImportWalks);
        Assert.Equal(0, seed.DiskProbes);

        var first = Complete(unit, seed, "main", Query);
        Assert.Contains("twice", Labels(first));
        var walks = seed.ImportWalks;
        var probes = seed.DiskProbes;
        Assert.True(walks > 0, "the first query looks the imports of the closure up");
        Assert.True(probes > 0, "and asks the loader whether 'app.dep.make' is a module");

        var second = Complete(unit, seed, "main", Query);
        Assert.Equal(first.Items, second.Items);
        Assert.Equal(walks, seed.ImportWalks);
        Assert.Equal(probes, seed.DiskProbes);
        Assert.Equal(0, second.Loaded);
    }

    [Fact]
    public void A_new_package_analysis_makes_a_new_seed_that_starts_from_nothing()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        Complete(unit, package.Seed, "main", Query);
        Assert.True(package.Seed!.ImportWalks > 0);

        // the dependency changes on disk and the package is analysed again
        Write("dep", Dep.Replace("twice", "thrice"));
        var (again, unit2) = Analyse();
        Assert.NotSame(package.Seed, again.Seed);
        Assert.Equal(0, again.Seed!.ImportWalks);
        var plain = Complete(unit2, null, "main", Query);
        var seeded = Complete(unit2, again.Seed, "main", Query);
        Assert.Contains("thrice", Labels(seeded));
        Assert.DoesNotContain("twice", Labels(seeded));
        Assert.Equal(Shown(plain), Shown(seeded));
    }

    [Fact]
    public void A_changed_import_list_is_looked_up_again_on_the_same_seed()
    {
        Write("dep", Dep);
        Write("other", "pub fn extra(): int { return 2; }\npub struct Thing { pub k: int, pub fn kk(): int { return this.k; } }\npub fn mk(): Thing { return Thing { k = 1 }; }\n");
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        var seed = package.Seed!;
        Complete(unit, seed, "main", Query);
        var walks = seed.ImportWalks;

        var more = "import app.dep { make };\nimport app.other { mk };\nfn main(): int { return mk().$; }\n";
        var (plain, seeded) = Both(package, unit, "main", more);
        Assert.Contains("kk", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(0, seeded.Loaded);
        Assert.True(seed.ImportWalks > walks, "the module that came with the new import is looked up");

        // and back to the first list
        var (plain2, seeded2) = Both(package, unit, "main", Query);
        Assert.Equal(Shown(plain2), Shown(seeded2));
        Assert.DoesNotContain("kk", Labels(seeded2));
    }

    [Fact]
    public void A_dependency_edited_in_an_open_buffer_is_noticed_after_the_seed_was_warm()
    {
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        var (package, unit) = Analyse();
        var warm = Complete(unit, package.Seed, "main", Query);
        Assert.Contains("twice", Labels(warm));
        Assert.Equal(0, warm.Loaded);

        var overlay = new Dictionary<string, string>(DocumentUri.PathComparer)
        {
            [Path.GetFullPath(Path.Combine(_dir, "src", "dep.lyr"))] = Dep.Replace("twice", "thrice"),
        };
        var (plain, seeded) = Both(package, unit, "main", Query, overlay);
        Assert.Contains("thrice", Labels(plain));
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Equal(plain.Loaded, seeded.Loaded);

        // closed again: the buffer is as the package was checked, and the seed serves
        var (plain3, seeded3) = Both(package, unit, "main", Query);
        Assert.Equal(Shown(plain3), Shown(seeded3));
        Assert.Equal(0, seeded3.Loaded);
    }

    [Fact]
    public void A_name_under_a_module_that_is_a_module_is_found_after_it_was_missing()
    {
        // a name that was no module under the seed is remembered as none; a module that really is
        // one is never asked about as an item, so it is found whenever it is imported
        Write("dep", Dep);
        Write("main", "import app.dep { make };\nfn main(): int { return make().n; }\n");
        Write("other", "pub fn extra(): int { return 2; }\n");
        var (package, unit) = Analyse();
        Complete(unit, package.Seed, "main", Query);
        var (plain, seeded) = Both(package, unit, "main",
            "import app.dep { make };\nimport app.other { extra };\nfn main(): int { return extra() + make().$; }\n");
        Assert.Equal(Shown(plain), Shown(seeded));
        Assert.Empty(Findings(unit, package.Seed, "main", "import app.dep { make };\nimport app.other { extra };\nfn main(): int { return extra() + make().n; }\n"));
    }
}
