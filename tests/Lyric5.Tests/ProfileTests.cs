using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// Build profiles: the four built in, changed or named by the root
/// manifest with <c>inherits</c>; their fields — <c>opt</c>, <c>debugInfo</c>, <c>lto</c>,
/// <c>denyWarnings</c>, <c>overflowChecks</c>, <c>fastMath</c> —; the field
/// flags over the profile, and <c>LYRIC_PROFILE</c> under <c>--profile</c>. Through
/// <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class ProfileTests
{
    private static Manifest Read(string profiles)
    {
        var dir = Package(("lyric.toml", AppManifest + "\n" + profiles));
        return Manifest.Read(Path.Combine(dir, "lyric.toml"));
    }

    /// <summary>The built-in profiles' flags are what the build always gave them: a profile record
    /// changed no object's cache key. The own collector adds nothing; Boehm says so with a define
    /// that keeps the allocation functions out of line — asked of both explicitly.</summary>
    [Fact]
    public void The_built_in_profiles_keep_their_flags()
    {
        BuildProfile Own(Profile p) => BuildProfile.Of(p) with { Gc = Collector.Immix };
        Assert.Equal(["-O0", "-g", "-fno-strict-aliasing", "-UNDEBUG"], Own(Profile.Debug).Codegen);
        Assert.Equal(["-O2", "-g", "-fno-strict-aliasing", "-DNDEBUG"], Own(Profile.Release).Codegen);
        Assert.Equal(["-O1", "-g", "-fno-strict-aliasing", "-UNDEBUG", "-fno-omit-frame-pointer"], Own(Profile.Asan).Codegen);
        Assert.Equal(["-O1", "-g", "-fno-strict-aliasing", "-UNDEBUG", "-fno-omit-frame-pointer"], Own(Profile.Tsan).Codegen);
        Assert.Empty(BuildProfile.Of(Profile.Release).ProgramFlags);
        Assert.Equal(["-O2", "-g", "-fno-strict-aliasing", "-DNDEBUG", "-DLYR_GC_BOEHM"], (BuildProfile.Of(Profile.Release) with { Gc = Collector.Boehm }).Codegen);
    }

    [Fact]
    public void A_field_is_a_flag()
    {
        var release = BuildProfile.Of(Profile.Release) with { Opt = 3, DebugInfo = false, Lto = true, FastMath = true, Gc = Collector.Immix };
        Assert.Equal(["-O3", "-g0", "-fno-strict-aliasing", "-DNDEBUG", "-flto=thin"], release.Codegen);
        Assert.Equal(["-ffast-math", "-ffp-contract=fast"], release.ProgramFlags);
    }

    /// <summary>The field <c>gc</c>: the own collector unless a profile asks for Boehm;
    /// a profile of the manifest inherits it like any field.</summary>
    [Fact]
    public void A_profile_chooses_its_collector()
    {
        Assert.Equal(Collector.Immix, BuildProfile.Of(Profile.Release).Gc);
        var manifest = Read("[profile.release]\ngc = \"boehm\"\n\n[profile.bench]\ninherits = \"release\"\n");
        Assert.Equal(Collector.Boehm, Profiles.Resolve(manifest, "release").Gc);
        Assert.Equal(Collector.Boehm, Profiles.Resolve(manifest, "bench").Gc);
        Assert.Equal(Collector.Immix, Profiles.Resolve(manifest, "debug").Gc);
    }

    /// <summary>Choosing the collector Lyric began with warns; the own one does not, a flag that
    /// takes a manifest's choice back with it.</summary>
    [Theory]
    [InlineData("[profile.debug]\ngc = \"boehm\"\n", new string[0], "'gc = \"boehm\"' of the profile 'debug' is deprecated")]
    [InlineData("", new[] { "--gc", "boehm" }, "'--gc boehm' is deprecated")]
    [InlineData("", new string[0], null)]
    [InlineData("[profile.debug]\ngc = \"boehm\"\n", new[] { "--gc", "immix" }, null)]
    public void Asking_for_the_old_collector_warns(string manifest, string[] options, string? said)
    {
        var dir = Package(("lyric.toml", AppManifest + manifest), ("src/main.lyr", "fn main(): void {\n}\n"));
        var (exit, _, error) = Run(["check", "-C", dir, .. options]);
        Assert.True(exit == 0, error);
        if (said is null) Assert.DoesNotContain("LYR-PKG0013", error);
        else Assert.Contains("warning[LYR-PKG0013]: " + said, error);
    }

    /// <summary>The warning is a lint: a level turns it off or makes it an error.</summary>
    [Theory]
    [InlineData("", new[] { "-A", "deprecated-setting" }, 0, null)]
    [InlineData("\n[lints]\nallow = [\"deprecated-setting\"]\n", new string[0], 0, null)]
    [InlineData("", new[] { "-D", "warnings" }, 1, "error[LYR-PKG0013]")]
    public void The_old_collectors_warning_takes_a_level(string manifest, string[] options, int code, string? said)
    {
        var dir = Package(("lyric.toml", AppManifest + "\n[profile.debug]\ngc = \"boehm\"\n" + manifest),
            ("src/main.lyr", "fn main(): void {\n}\n"));
        var (exit, _, error) = Run(["check", "-C", dir, .. options]);
        Assert.Equal(code, exit);
        if (said is null) Assert.DoesNotContain("LYR-PKG0013", error);
        else Assert.Contains(said, error);
    }

    [Fact]
    public void The_gc_flag_chooses_the_collector_for_one_build()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Increment));
        Assert.Equal("-2147483648\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", "boehm", "--no-overflow-checks"));
        Assert.Equal("-2147483648\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", "immix", "--no-overflow-checks"));
    }

    /// <summary>A build that goes back to a collector built before links again: its archive and the
    /// program's objects are cached, older than the binary the other collector made, and that binary
    /// was taken for up to date — the Boehm twins of bench/gc ran the own collector. The program
    /// says which it runs: the own collector collects young, Boehm never — asked through
    /// <c>lyr_gc_stat</c>, whose <c>int64_t</c> is Lyric's <c>int</c> on every target (a <c>size_t</c>
    /// counter declared <c>uint64</c> conflicts on macOS, where the two are different types).</summary>
    [Fact]
    public void A_build_under_the_other_collector_links_again()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", WhichCollector));
        Assert.Equal("young\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", "immix"));
        Assert.Equal("full only\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", "boehm"));
        Assert.Equal("young\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", "immix"));
        Assert.Equal("full only\n", BuildAndRun(dir, "app", "build", "-C", dir, "--gc", "boehm"));
    }

    private const string WhichCollector = "import std.io { println };\n\n"
        + "extern \"C\" fn lyr_gc_stat(which: int): int;\n\n"
        + "fn main(): void {\n"
        + "    var kept = 0;\n"
        + "    var i = 0;\n"
        + "    while (i < 300000) {\n"
        + "        let xs: List<int> = List.new();\n"
        + "        xs.push(i);\n"
        + "        kept = kept + xs.length();\n"
        + "        i = i + 1;\n"
        + "    }\n"
        + "    println(if (lyr_gc_stat(1) > 0) \"young\" else \"full only\");\n"
        + "}\n";

    [Fact]
    public void A_manifest_changes_a_built_in_profile()
    {
        var release = Profiles.Resolve(Read("[profile.release]\nlto = true\nopt = 3\n"), "release");
        Assert.Equal(BuildProfile.Of(Profile.Release) with { Lto = true, Opt = 3 }, release);
        Assert.Equal(BuildProfile.Of(Profile.Debug), Profiles.Resolve(Read("[profile.release]\nlto = true\n"), "debug"));
    }

    /// <summary>A profile of the manifest's own is the one it inherits from — as the manifest has
    /// that one — with its own fields over it, under its own name.</summary>
    [Fact]
    public void A_profile_of_the_manifest_inherits_from_one()
    {
        var manifest = Read("[profile.release]\nlto = true\n\n[profile.staging]\ninherits = \"release\"\ndebugInfo = false\n\n"
                            + "[profile.bench]\ninherits = \"staging\"\nopt = 3\n");
        Assert.Equal(BuildProfile.Of(Profile.Release) with { Name = "staging", Lto = true, DebugInfo = false },
            Profiles.Resolve(manifest, "staging"));
        Assert.Equal(BuildProfile.Of(Profile.Release) with { Name = "bench", Lto = true, DebugInfo = false, Opt = 3 },
            Profiles.Resolve(manifest, "bench"));
        Assert.Equal(["debug", "release", "asan", "tsan", "bench", "staging"], Profiles.Known(manifest));
    }

    [Theory]
    [InlineData("[profile.release]\ninherits = \"debug\"\n", "LYR-PKG0002", "[profile.release] is built in and inherits from nothing")]
    [InlineData("[profile.staging]\nopt = 1\n", "LYR-PKG0002", "[profile.staging] is the manifest's own and inherits from a profile")]
    [InlineData("[profile.staging]\ninherits = \"prod\"\n", "LYR-PKG0002", "inherits from 'prod', which is no profile")]
    [InlineData("[profile.a]\ninherits = \"b\"\n\n[profile.b]\ninherits = \"a\"\n", "LYR-PKG0002", "inherits from itself")]
    [InlineData("[profile.debug]\nopt = 4\n", "LYR-PKG0002", "'opt' of [profile.debug] is a level from 0 to 3")]
    [InlineData("[profile.debug]\nlto = \"yes\"\n", "LYR-PKG0002", "'lto' of [profile.debug] is true or false")]
    [InlineData("[profile.debug]\nspeed = 3\n", "LYR-PKG0003", "[profile.debug] has no key 'speed'")]
    [InlineData("[profile.debug]\ngc = \"mark-sweep\"\n", "LYR-PKG0002", "'gc' of [profile.debug] is \"immix\" or \"boehm\"")]
    [InlineData("[profile.debug]\ngc = true\n", "LYR-PKG0002", "'gc' of [profile.debug] is \"immix\" or \"boehm\"")]
    [InlineData("[profile.Fast]\ninherits = \"release\"\n", "LYR-PKG0002", "'Fast' is no profile name")]
    public void A_profile_table_is_checked(string profiles, string code, string why)
    {
        var e = Assert.Throws<ManifestException>(() => Read(profiles));
        Assert.Equal(code, e.Code);
        Assert.Contains(why, e.Message);
    }

    private const string Increment = "import std.io { println };\n\nfn inc(x: int32): int32 {\n    return x + 1;\n}\n\n"
                                     + "fn main(): void {\n    println(f\"{inc(2147483647)}\");\n}\n";

    /// <summary>Overflow panics in every profile — unless a profile says otherwise, and then
    /// <c>+</c> wraps.</summary>
    [Fact]
    public void A_profile_without_overflow_checks_wraps()
    {
        var dir = Package(("lyric.toml", AppManifest + "\n[profile.debug]\noverflowChecks = false\n"), ("src/main.lyr", Increment));
        Assert.Equal("-2147483648\n", BuildAndRun(dir, "app", "build", "-C", dir));

        var plain = Package(("lyric.toml", AppManifest), ("src/main.lyr", Increment));
        var (exit, _, error) = Run("build", "-C", plain);
        Assert.True(exit == 0, error);
        var host = Target.Host;
        var ran = ProcessRunner.Run(Path.Combine(plain, "out", "debug", host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
        Assert.Equal(101, ran.ExitCode);
        Assert.Contains("LYR-RT0002", ran.Stderr);
    }

    /// <summary>What <c>profile</c> holds is the build's: a release build after a debug one of the
    /// same program reads its own profile, not the C the debug build left in the cache — and
    /// back again.</summary>
    [Fact]
    public void A_build_reads_its_own_profile_after_another()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", WhichProfile));
        var host = Target.Host;
        string Ran(string profile)
        {
            var (exit, _, error) = Run("build", "-C", dir, "--profile", profile);
            Assert.True(exit == 0, error);
            var ran = ProcessRunner.Run(Path.Combine(dir, "out", profile, host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
            Assert.True(ran.ExitCode == 0, ran.Stderr);
            return ran.Stdout.Replace("\r\n", "\n");
        }
        Assert.Equal("debug true\n", Ran("debug"));
        Assert.Equal("release false\n", Ran("release"));
        Assert.Equal("debug true\n", Ran("debug"));
    }

    private const string WhichProfile = "import std.io { println };\n\n"
        + "fn main(): void {\n"
        + "    println(f\"{profile.name} {profile.debug}\");\n"
        + "}\n";

    [Fact]
    public void A_field_flag_changes_the_profile_for_one_build()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Increment));
        Assert.Equal("-2147483648\n", BuildAndRun(dir, "app", "build", "-C", dir, "--no-overflow-checks"));
        var (exit, output, error) = Run("build", "-C", dir, "--emit", "c", "--no-overflow-checks");
        Assert.True(exit == 0, error);
        // The whole program wraps, the standard library's code too: the profile is the program's.
        Assert.Contains("LYR_WRAP_ADD(int32_t, ", output);
        Assert.DoesNotContain("LYR_CHECKED_ADD", output);
    }

    /// <summary>Without overflow checks the arithmetic wraps, and division, remainder and shifts
    /// stay checked — a zero divisor, a count past the width.</summary>
    [Theory]
    [InlineData("7 / zero", "LYR-RT0001")]
    [InlineData("7 % zero", "LYR-RT0001")]
    [InlineData("1 << (zero + 64)", "LYR-RT0002")]
    public void Without_overflow_checks_division_and_shifts_stay_checked(string expression, string code)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr",
            $"import std.io {{ println }};\n\nfn main(): void {{\n    var zero = 0;\n    zero = zero * 1;\n    println(f\"{{{expression}}}\");\n}}\n"));
        var (exit, _, error) = Run("build", "-C", dir, "--no-overflow-checks");
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var ran = Lyric5.Toolchain.ProcessRunner.Run(
            Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 101, $"exit {ran.ExitCode}\nstderr:\n{ran.Stderr}");
        Assert.Contains(code, ran.Stderr);
    }

    /// <summary>A profile that denies warnings fails a build that warns: it is <c>-D warnings</c>, so
    /// each warning is the error, and its note names the profile; <c>--deny-warnings</c> is the same.</summary>
    [Fact]
    public void A_profile_that_denies_warnings_fails_a_build_that_warns()
    {
        var main = "import std.io { println };\n\nfn main(): void {\n}\n";
        var dir = Package(("lyric.toml", AppManifest + "\n[profile.debug]\ndenyWarnings = true\n"), ("src/main.lyr", main));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains("src/main.lyr", error.Replace('\\', '/'));
        Assert.Contains("error[LYR-SEM0072]: ", error);
        Assert.DoesNotContain("warning[", error);
        Assert.Contains("note: 'unused-import' is denied by denyWarnings of the profile 'debug'", error);
        Assert.Equal(0, Run("build", "-C", dir, "--no-deny-warnings").Exit);
        var plain = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        Assert.Equal(1, Run("build", "-C", plain, "--deny-warnings").Exit);
    }

    [Fact]
    public void A_profile_of_the_manifest_builds_into_its_own_directory()
    {
        var dir = Package(("lyric.toml", AppManifest + "\n[profile.staging]\ninherits = \"release\"\n"),
            ("src/main.lyr", "import std.io { println };\n\nfn main(): void {\n    println(\"staged\");\n}\n"));
        var (exit, _, error) = Run("build", "-C", dir, "--profile", "staging");
        Assert.True(exit == 0, error);
        var host = Target.Host;
        Assert.True(File.Exists(Path.Combine(dir, "out", "staging", host.Triple, "app" + host.ExecutableSuffix)));
    }

    [Fact]
    public void LYRIC_PROFILE_names_the_profile_where_the_command_line_does_not()
    {
        var dir = Package(("lyric.toml", AppManifest + "\n[profile.staging]\ninherits = \"debug\"\n"),
            ("src/main.lyr", "fn main(): void {\n}\n"));
        var saved = Environment.GetEnvironmentVariable("LYRIC_PROFILE");
        try
        {
            Environment.SetEnvironmentVariable("LYRIC_PROFILE", "staging");
            Assert.Equal(0, Run("build", "-C", dir).Exit);
            var host = Target.Host;
            Assert.True(File.Exists(Path.Combine(dir, "out", "staging", host.Triple, "app" + host.ExecutableSuffix)));

            Environment.SetEnvironmentVariable("LYRIC_PROFILE", "prod");
            var (exit, _, error) = Run("build", "-C", dir);
            Assert.Equal(2, exit);
            Assert.Contains("error[LYR-CLI0003]: unknown profile 'prod': debug, release, asan, tsan, staging", error);
            Assert.Equal(0, Run("build", "-C", dir, "--profile", "debug").Exit);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LYRIC_PROFILE", saved);
        }
    }

    [Theory]
    [InlineData(new[] { "--opt", "4" }, "'--opt' is a level from 0 to 3 or size, not '4'")]
    [InlineData(new[] { "--lto", "--no-lto" }, "'--lto' and '--no-lto' ask for opposite things")]
    [InlineData(new[] { "--profile", "fast" }, "unknown profile 'fast': debug, release, asan, tsan")]
    [InlineData(new[] { "--gc", "refcount" }, "'--gc' is immix or boehm, not 'refcount'")]
    public void A_profile_option_is_checked(string[] options, string why)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "fn main(): void {\n}\n"));
        var (exit, _, error) = Run(["build", "-C", dir, .. options]);
        Assert.Equal(2, exit);
        Assert.Contains("error[LYR-CLI0003]: " + why, error);
    }
}
