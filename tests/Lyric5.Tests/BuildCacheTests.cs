using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>A package's <c>out/cache</c> is pruned after a build (<see cref="BuildCache"/>).</summary>
[Collection("console")]
public class BuildCacheTests
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string Cache(params (string Path, int Size, int DaysOld)[] files)
    {
        var dir = TestDirectories.Fresh("lyric5-cache-");
        foreach (var (path, size, days) in files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, new byte[size]);
            File.SetLastWriteTimeUtc(full, Now - TimeSpan.FromDays(days));
        }
        return dir;
    }

    private static string[] Files(string dir) =>
        [.. Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).Where(f => f != "used").Order(StringComparer.Ordinal)];

    private static void Prune(string dir, long maxBytes = long.MaxValue, params string[] used) =>
        BuildCache.Prune(dir, [.. used.Select(u => Path.Combine(dir, u))], Now, TimeSpan.FromDays(14), maxBytes);

    [Fact]
    public void What_no_build_used_for_long_goes()
    {
        var dir = Cache(("units/old.c", 10, 30), ("units/new.c", 10, 1), ("x/obj/old.o", 10, 15), ("app-k.units", 10, 40));
        Prune(dir);
        Assert.Equal(["units/new.c"], Files(dir));
        Assert.False(Directory.Exists(Path.Combine(dir, "x")));
    }

    [Fact]
    public void A_use_counts_however_old_the_file_is()
    {
        var dir = Cache(("units/a.c", 10, 90), ("units/b.c", 10, 90));
        BuildCache.Mark(dir, [Path.Combine(dir, "units/a.c")], Now - TimeSpan.FromDays(3));
        Prune(dir);
        Assert.Equal(["units/a.c"], Files(dir));
    }

    [Fact]
    public void Past_the_size_the_least_recently_used_goes_first()
    {
        var dir = Cache(("units/a.c", 100, 3), ("units/b.c", 100, 2), ("units/c.c", 100, 1));
        Prune(dir, maxBytes: 250);
        Assert.Equal(["units/b.c", "units/c.c"], Files(dir));
    }

    [Fact]
    public void What_was_used_in_the_last_two_days_never_goes_for_the_size()
    {
        var dir = Cache(("units/a.c", 100, 3), ("units/b.c", 100, 1), ("units/c.c", 100, 0));
        Prune(dir, maxBytes: 10);
        Assert.Equal(["units/b.c", "units/c.c"], Files(dir));
    }

    [Fact]
    public void What_the_build_used_stays_whatever_its_size_and_age()
    {
        var dir = Cache(("units/a.c", 100, 90), ("units/b.c", 100, 3));
        Prune(dir, maxBytes: 10, "units/a.c");
        Assert.Equal(["units/a.c"], Files(dir));
    }

    [Fact]
    public void A_list_of_units_and_the_files_named_after_it_are_one_entry()
    {
        var dir = Cache(("app-k.units", 10, 90), ("app-k.units.said", 10, 90), ("app-k.units.hdr", 10, 90), ("app-j.units", 10, 90));
        Prune(dir, long.MaxValue, "app-k.units");
        Assert.Equal(["app-k.units", "app-k.units.hdr", "app-k.units.said"], Files(dir));
    }

    [Fact]
    public void Bindings_are_the_front_end_s_and_stay()
    {
        var dir = Cache(("bindings/t/p/geo.lyr", 10, 90), ("units/a.c", 10, 90));
        Prune(dir, maxBytes: 0);
        Assert.Equal(["bindings/t/p/geo.lyr"], Files(dir));
    }

    [Fact]
    public void A_use_noted_within_the_day_writes_nothing_and_prunes_nothing()
    {
        var dir = Cache(("units/a.c", 10, 90), ("units/old.c", 10, 90));
        BuildCache.Mark(dir, [Path.Combine(dir, "units/a.c")], Now - TimeSpan.FromHours(2));
        var ledger = File.ReadAllText(Path.Combine(dir, "used"));
        BuildCache.Keep(dir, [Path.Combine(dir, "units/a.c")], prune: true, Now);
        Assert.Equal(["units/a.c", "units/old.c"], Files(dir));
        Assert.Equal(ledger, File.ReadAllText(Path.Combine(dir, "used")));

        // a day later the same build notes the use, and prunes
        BuildCache.Keep(dir, [Path.Combine(dir, "units/a.c")], prune: true, Now + TimeSpan.FromDays(1));
        Assert.Equal(["units/a.c"], Files(dir));
    }

    [Fact]
    public void A_build_removes_what_is_stale_and_the_next_compiles_nothing()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void { let _ = 1; }\n"));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var cache = Path.Combine(dir, "out", "cache");
        var stale = Path.Combine(cache, "units", "mod-stale.c");
        File.WriteAllText(stale, "");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(30));

        // a change: what it compiles is not noted yet, so this build prunes
        File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), "fn main(): void { let _ = 2; }\n");
        (exit, _, error) = Run("build", "-C", dir, "-v");
        Assert.True(exit == 0, error);
        Assert.False(File.Exists(stale));

        (exit, _, error) = RunRaw("build", "-C", dir, "-v");
        Assert.True(exit == 0, error);
        Assert.DoesNotContain("Compiled", error);
        Assert.DoesNotContain("Compiling", error);
    }

    [Fact]
    public void A_unit_that_is_gone_from_the_cache_is_emitted_again()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void { let _ = 1; }\n"));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        foreach (var unit in Directory.EnumerateFiles(Path.Combine(dir, "out", "cache", "units"), "*.c"))
            File.Delete(unit);
        (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
    }

    [Fact]
    public void One_unit_gives_one_object_wherever_the_compiler_keeps_its_files()
    {
        var dir = TestDirectories.Fresh("lyric5-cache-");
        var source = Path.Combine(dir, "a.c");
        File.WriteAllText(source, "int f(int x) { return x + 1; }\n");
        var compiler = CCompiler.Locate(CCompilerKind.Zig)!;
        byte[] Object(string cache) => File.ReadAllBytes(
            new CBuild(compiler, Target.Host, BuildProfile.Of(Profile.Debug), Path.Combine(dir, cache))
                .CompileOne(new CUnit(source, [], [])));
        Assert.Equal(Object("one"), Object("two"));
    }
}
