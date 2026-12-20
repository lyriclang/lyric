using Lyric5.Toolchain;

namespace Lyric5.Tests;

public class ToolchainTests
{
    [Theory]
    [InlineData("x86_64-linux-gnu", "x86_64", TargetOs.Linux, "")]
    [InlineData("aarch64-linux-gnu", "aarch64", TargetOs.Linux, "")]
    [InlineData("x86_64-windows-gnu", "x86_64", TargetOs.Windows, ".exe")]
    [InlineData("aarch64-macos", "aarch64", TargetOs.MacOs, "")]
    public void A_triple_names_architecture_and_system(string triple, string arch, TargetOs os, string suffix)
    {
        var target = Target.Parse(triple);
        Assert.Equal(arch, target.Arch);
        Assert.Equal(os, target.Os);
        Assert.Equal(suffix, target.ExecutableSuffix);
    }

    [Theory]
    [InlineData("x86_64")]
    [InlineData("riscv64-linux-gnu")]
    [InlineData("x86_64-freebsd")]
    public void Anything_else_is_refused(string triple) =>
        Assert.Throws<ArgumentException>(() => Target.Parse(triple));

    [Fact]
    public void Tier_1_is_the_five_targets_of_the_plan()
    {
        Assert.Equal(
            ["x86_64-linux-gnu", "aarch64-linux-gnu", "x86_64-windows-gnu", "aarch64-macos", "x86_64-macos"],
            Target.Tier1.Select(t => t.Triple));
    }

    [Fact]
    public void The_sanitizer_profiles_refuse_a_compiler_without_their_runtime()
    {
        var zig = new CCompiler(CCompilerKind.Zig, "/usr/bin/zig", "0.16.0");
        var cache = TestDirectories.Fresh("lyric5-cbuild-");
        var refusal = Assert.Throws<CBuildException>(() => new CBuild(zig, Target.Host, Profile.Asan, cache));
        Assert.Contains("needs clang", refusal.Message);
    }

    [Fact]
    public void Only_zig_crosses_without_a_sysroot()
    {
        var gcc = new CCompiler(CCompilerKind.Gcc, "/usr/bin/gcc", "15");
        var other = Target.Tier1.First(t => t.Triple != Target.Host.Triple);
        var cache = TestDirectories.Fresh("lyric5-cbuild-");
        Assert.Throws<CBuildException>(() => new CBuild(gcc, other, Profile.Debug, cache));
    }

    [Fact]
    public void An_uninstrumented_unit_keeps_the_codegen_flags_and_loses_the_sanitizers()
    {
        var clang = new CCompiler(CCompilerKind.Clang, "/usr/bin/clang", "22");
        var cache = TestDirectories.Fresh("lyric5-cbuild-");
        var build = new CBuild(clang, Target.Host, Profile.Asan, cache);

        var instrumented = build.FlagsFor(new CUnit("a.c", [], []));
        var plain = build.FlagsFor(new CUnit("b.c", [], [], Instrument: false));

        Assert.Contains("-fsanitize=address,undefined", instrumented);
        Assert.DoesNotContain(plain, f => f.StartsWith("-fsanitize", StringComparison.Ordinal));
        Assert.Contains("-fno-omit-frame-pointer", plain);
    }

    /// <summary>Lyric reads and writes memory through <c>Ptr.cast</c>, and the generated C is
    /// read by the same words — a type-based alias analysis would let the C compiler assume what
    /// the language does not promise. Every unit of every profile, target and compiler is compiled
    /// without it, and so is the link (a gcc LTO link compiles again).</summary>
    [Theory]
    [InlineData(Profile.Debug, CCompilerKind.Zig)]
    [InlineData(Profile.Release, CCompilerKind.Zig)]
    [InlineData(Profile.Release, CCompilerKind.Gcc)]
    [InlineData(Profile.Release, CCompilerKind.Clang)]
    [InlineData(Profile.Asan, CCompilerKind.Clang)]
    [InlineData(Profile.Tsan, CCompilerKind.Clang)]
    public void No_unit_is_compiled_under_strict_aliasing(Profile profile, CCompilerKind kind)
    {
        var cache = TestDirectories.Fresh("lyric5-alias-");
        var compiler = new CCompiler(kind, "/usr/bin/" + kind.ToString().ToLowerInvariant(), "1");
        var units = new[]
        {
            new CUnit("a.c", [], []),
            new CUnit("b.c", [], [], Instrument: false, ExtraFlags: ["-w", "-std=gnu11"]),
        };
        foreach (var target in Target.Tier1)
        {
            if (kind != CCompilerKind.Zig && target.Triple != Target.Host.Triple) continue;
            foreach (var lto in new[] { false, true })
            {
                var build = new CBuild(compiler, target, BuildProfile.Of(profile) with { Lto = lto }, cache);
                foreach (var unit in units)
                    Assert.Contains("-fno-strict-aliasing", build.FlagsFor(unit));
            }
        }
    }

    [Fact]
    public void The_cache_key_moves_with_a_header_and_stays_without_a_change()
    {
        var dir = TestDirectories.Fresh("lyric5-key-");
        var include = Directory.CreateDirectory(Path.Combine(dir, "include")).FullName;
        File.WriteAllText(Path.Combine(dir, "a.c"), "#include \"h.h\"\nint f(void) { return H; }\n");
        File.WriteAllText(Path.Combine(include, "h.h"), "#define H 1\n");
        var build = new CBuild(new CCompiler(CCompilerKind.Zig, "/usr/bin/zig", "0.16.0"), Target.Host, Profile.Debug,
            Path.Combine(dir, "cache"));
        var unit = new CUnit(Path.Combine(dir, "a.c"), [], [include]);

        var first = build.CacheKey(unit);
        Assert.Equal(first, build.CacheKey(unit));

        File.WriteAllText(Path.Combine(include, "h.h"), "#define H 2\n");
        Assert.NotEqual(first, build.CacheKey(unit));
    }

    [Fact]
    public void Compile_recompiles_when_a_header_changes_between_calls_on_the_same_CBuild()
    {
        var compiler = CCompiler.Locate();
        if (compiler is null) return;
        var dir = TestDirectories.Fresh("lyric5-compile-hdr-");
        var include = Directory.CreateDirectory(Path.Combine(dir, "include")).FullName;
        var src = Path.Combine(dir, "a.c");
        File.WriteAllText(src, "#include \"h.h\"\nint f(void) { return H; }\n");
        File.WriteAllText(Path.Combine(include, "h.h"), "#define H 1\n");
        var build = new CBuild(compiler, Target.Host, Profile.Debug, Path.Combine(dir, "cache"));
        var unit = new CUnit(src, [], [include]);

        var obj1 = build.Compile([unit])[0];
        var obj1Again = build.Compile([unit])[0];
        Assert.Equal(obj1, obj1Again);

        File.WriteAllText(Path.Combine(include, "h.h"), "#define H 2\n");
        var obj2 = build.Compile([unit])[0];
        Assert.NotEqual(obj1, obj2);
        Assert.True(File.Exists(obj2));
    }

    [Fact]
    public void Compiler_flags_adapt_gcc_lto_and_keep_release_debug_info()
    {
        var cache = TestDirectories.Fresh("lyric5-flags-");
        var zig = new CCompiler(CCompilerKind.Zig, "/usr/bin/zig", "0.16.0");
        var gcc = new CCompiler(CCompilerKind.Gcc, "/usr/bin/gcc", "15");
        var unit = new CUnit("a.c", [], []);

        var zigRelease = new CBuild(zig, Target.Parse("x86_64-linux-gnu"), BuildProfile.Of(Profile.Release) with { Lto = true }, cache).FlagsFor(unit);
        Assert.Contains("-g", zigRelease);
        Assert.Contains("-flto=thin", zigRelease);

        var gccRelease = new CBuild(gcc, Target.Host, BuildProfile.Of(Profile.Release) with { Lto = true }, cache).FlagsFor(unit);
        Assert.Contains("-g", gccRelease);
        Assert.DoesNotContain("-flto=thin", gccRelease);
        if (Target.Host.Os != TargetOs.MacOs) Assert.Contains("-flto", gccRelease);
        else Assert.DoesNotContain("-flto", gccRelease);
    }

    [Fact]
    public void InstalledZig_discovers_compatible_newer_or_older_014_plus_versions()
    {
        var root = TestDirectories.Fresh("lyric5-zig-home-");
        Assert.Null(LyricHome.InstalledZig(root));

        var oldBin = LyricHome.ZigBinary(root, "0.13.0");
        Directory.CreateDirectory(Path.GetDirectoryName(oldBin)!);
        File.WriteAllText(oldBin, "");
        Assert.Null(LyricHome.InstalledZig(root));

        var compatibleBin = LyricHome.ZigBinary(root, "0.17.1");
        Directory.CreateDirectory(Path.GetDirectoryName(compatibleBin)!);
        File.WriteAllText(compatibleBin, "");
        Assert.Equal(compatibleBin, LyricHome.InstalledZig(root));

        var pinnedBin = LyricHome.ZigBinary(root, LyricHome.ZigVersion);
        Directory.CreateDirectory(Path.GetDirectoryName(pinnedBin)!);
        File.WriteAllText(pinnedBin, "");
        Assert.Equal(pinnedBin, LyricHome.InstalledZig(root));
    }

    [Fact]
    public void ToolchainHome_BinaryOf_falls_back_to_legacy_lyric5_binary()
    {
        var home = new Lyric5.Build.ToolchainHome(TestDirectories.Fresh("lyric-home-"));
        var suffix = Target.Host.ExecutableSuffix;

        var oldVersion = "5.0.0-dev.20261119+0000000";
        var oldDir = home.DirectoryOf(oldVersion);
        Directory.CreateDirectory(oldDir);
        var legacy = Path.Combine(oldDir, "lyric5" + suffix);
        File.WriteAllText(legacy, "");
        Assert.Equal(legacy, home.BinaryOf(oldVersion));

        var newVersion = "5.0.0";
        var newDir = home.DirectoryOf(newVersion);
        Directory.CreateDirectory(newDir);
        var primary = Path.Combine(newDir, "lyric" + suffix);
        File.WriteAllText(primary, "");
        Assert.Equal(primary, home.BinaryOf(newVersion));
    }

    private static Lyric5.Build.ToolchainHome HomeWith(params string[] versions)
    {
        var home = new Lyric5.Build.ToolchainHome(TestDirectories.Fresh("lyric-home-"));
        foreach (var version in versions)
        {
            Directory.CreateDirectory(home.DirectoryOf(version));
            File.WriteAllText(Path.Combine(home.DirectoryOf(version), Lyric5.Toolchain.ToolchainManifest.FileName), "{}");
        }
        home.SetDefault(versions[0]);
        return home;
    }

    [Fact]
    public void Remove_deletes_a_toolchain_nothing_holds()
    {
        var home = HomeWith("9.0.0", "8.0.0");
        Assert.Null(home.Remove("8.0.0", home.DirectoryOf("9.0.0")));
        Assert.Equal(new[] { "9.0.0" }, home.Installed());
        Assert.Equal(new[] { "9.0.0" }, Directory.GetDirectories(home.Toolchains).Select(d => Path.GetFileName(d)).ToArray());
    }

    [Fact]
    public void Remove_refuses_a_toolchain_whose_program_runs_and_force_sets_it_aside_for_the_next_sweep()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a running file may be deleted: the behaviour stays
        var home = HomeWith("9.0.0", "8.0.0");
        var program = Path.Combine(home.DirectoryOf("8.0.0"), "lyric.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), program);
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, "-n 60 127.0.0.1")
        {
            WorkingDirectory = Path.GetTempPath(), CreateNoWindow = true, UseShellExecute = false,
        })!;
        try
        {
            var refused = Assert.Throws<Lyric5.Build.ToolchainException>(() => home.Remove("8.0.0", home.DirectoryOf("9.0.0")));
            Assert.Equal("LYR-CLI0025", refused.Code);
            Assert.Contains($"pid {running.Id}", refused.Message);
            Assert.Equal(new[] { "9.0.0", "8.0.0" }, home.Installed());
            Assert.True(File.Exists(program));

            var aside = home.Remove("8.0.0", home.DirectoryOf("9.0.0"), force: true);
            Assert.NotNull(aside);
            Assert.Equal(new[] { "9.0.0" }, home.Installed());
            Assert.False(Directory.Exists(home.DirectoryOf("8.0.0")));
            home.SweepRemoved();
            Assert.True(Directory.Exists(aside)); // still held
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }
        home.SweepRemoved();
        Assert.Equal(new[] { "9.0.0" }, Directory.GetDirectories(home.Toolchains).Select(d => Path.GetFileName(d)).ToArray());
    }

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\user\app", true)]
    [InlineData(@"\\wsl$\Ubuntu\home\user\app", true)]
    [InlineData(@"\\server\share\dir", true)]
    [InlineData(@"//server/share/dir", true)]
    [InlineData(@"\\?\UNC\server\share\dir", true)]
    [InlineData(@"\\?\C:\local\dir", false)]
    [InlineData(@"C:\local\dir", false)]
    [InlineData("/home/user/app", false)]
    public void Unc_paths_are_detected_cross_platform(string path, bool expected) =>
        Assert.Equal(expected, UserCache.IsUncPath(path));

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\app\a.o", "\"//wsl.localhost/Ubuntu/home/app/a.o\"")]
    [InlineData(@"\\?\UNC\server\share\my dir\a.o", "\"//server/share/my dir/a.o\"")]
    [InlineData(@"-L\\wsl.localhost\Ubuntu\lib", "\"-L//wsl.localhost/Ubuntu/lib\"")]
    [InlineData(@"-I\\wsl.localhost\Ubuntu\inc", "\"-I//wsl.localhost/Ubuntu/inc\"")]
    [InlineData(@"-Wl,--out-implib,\\server\share\app.lib", "\"-Wl,--out-implib,//server/share/app.lib\"")]
    [InlineData(@"-ffile-prefix-map=\\wsl.localhost\Ubuntu\app=app", "\"-ffile-prefix-map=//wsl.localhost/Ubuntu/app=app\"")]
    [InlineData(@"C:\Users\dev\a.o", "\"C:\\\\Users\\\\dev\\\\a.o\"")]
    [InlineData("/tmp/my dir/a.o", "\"/tmp/my dir/a.o\"")]
    public void Response_file_quoting_normalizes_unc_paths_with_forward_slashes(string input, string expected) =>
        Assert.Equal(expected, CBuild.ResponseFileArgument(input));

    [Fact]
    public void Unc_stage_dir_is_deterministic_under_cache_root()
    {
        var cacheRoot = TestDirectories.Fresh("lyric5-user-cache-");
        const string uncCache = @"\\wsl.localhost\Ubuntu\home\user\app\out\cache";
        var staged = UserCache.StageDir(uncCache, cacheRoot);
        Assert.StartsWith(Path.Combine(cacheRoot, "stage"), staged);
        Assert.False(UserCache.IsUncPath(staged));
        Assert.Equal(staged, UserCache.StageDir(uncCache, cacheRoot));

        var localCache = TestDirectories.Fresh("lyric5-local-cache-");
        Assert.Equal(localCache, UserCache.StageDir(localCache, cacheRoot));
    }
}

[Collection("console")]
public class UncStagingTests
{
    [Fact]
    public void Unc_build_caches_are_staged_locally_under_user_cache()
    {
        var cacheRoot = TestDirectories.Fresh("lyric5-user-cache-");
        var previous = Environment.GetEnvironmentVariable("LYRIC_CACHE");
        Environment.SetEnvironmentVariable("LYRIC_CACHE", cacheRoot);
        try
        {
            const string uncCache = @"\\wsl.localhost\Ubuntu\home\user\app\out\cache";
            var staged = UserCache.StageDir(uncCache);
            Assert.StartsWith(Path.Combine(cacheRoot, "stage"), staged);

            var zig = new CCompiler(CCompilerKind.Zig, "/usr/bin/zig", "0.16.0");
            var build = new CBuild(zig, Target.Host, Profile.Debug, uncCache);
            Assert.StartsWith(staged, build.CacheDir);
            Assert.True(Directory.Exists(build.CacheDir));

            var project = new Lyric5.Build.Project(
                @"\\wsl.localhost\Ubuntu\home\user\app\src\main.lyr",
                "app", "app.main", @"\\wsl.localhost\Ubuntu\home\user\app", null);
            Assert.Equal(staged, Lyric5.Build.Pipeline.BuildCacheDir(project));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LYRIC_CACHE", previous);
        }
    }
}
