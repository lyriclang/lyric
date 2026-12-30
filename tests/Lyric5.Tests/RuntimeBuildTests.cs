using System.Buffers.Binary;
using Lyric5.Compiler;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// The runtime: <c>liblyr.a</c> builds for every Tier 1
/// target, and its test programs link and run on the host. These tests need zig — the toolchain
/// requires a C compiler, so a missing one is a failure here, not a skip.
/// </summary>
public class RuntimeBuildTests
{
    private static readonly string Root = RuntimeLayout.FindRoot(AppContext.BaseDirectory);

    /// <summary>Stable across runs, so the collector is compiled once per machine, not per test run.
    /// The directory is <c>lyric5-test-cache</c> under the temp directory unless
    /// <c>LYRIC5_TEST_CACHE</c> names another, which test runs that must share nothing set.</summary>
    private static readonly string Cache = CacheRoot(Environment.GetEnvironmentVariable("LYRIC5_TEST_CACHE"));

    /// <summary>The cache directory for the value of <c>LYRIC5_TEST_CACHE</c>: that value as an
    /// absolute path, or the default under the temp directory when it is unset or empty.</summary>
    internal static string CacheRoot(string? configured) =>
        string.IsNullOrEmpty(configured)
            ? Path.Combine(Path.GetTempPath(), "lyric5-test-cache")
            : Path.GetFullPath(configured);

    /// <summary>
    /// What a checkout builds by name — the programs under <c>bin/</c>, the emitted units under
    /// <c>emitted/</c> — in a directory of its own: two test runs in two worktrees at once ran each
    /// other's binary, linked between one's link and its run. The archives under
    /// <c>lib/</c> are named by their content and stay shared.
    /// </summary>
    private static readonly string Own = Path.Combine(Cache,
        "checkout-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Root)))[..8]);

    /// <summary>How long a file of the cache may go unused before a test run removes it.</summary>
    private static readonly TimeSpan CacheAge = TimeSpan.FromDays(7);

    /// <summary>
    /// The cache had no eviction: every program a test ever emitted stayed, for every version of
    /// the compiler — 2.6 GB on a tmpfs after some weeks, and a link then failed for want of space.
    /// Once per test process, before anything is built, the files nobody has read or written for
    /// <see cref="CacheAge"/> go, and the directories that emptied.
    /// </summary>
    static RuntimeBuildTests() => PruneCache(Cache, DateTime.UtcNow - CacheAge);

    /// <summary>Removes the files under <paramref name="cache"/> last read and last written before
    /// <paramref name="limit"/>, then the directories left empty; how many files went. A file that
    /// is in use, or gone already, is passed over: what a build needs again it builds again.</summary>
    internal static int PruneCache(string cache, DateTime limit)
    {
        if (!Directory.Exists(cache)) return 0;
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(file);
                    var used = info.LastAccessTimeUtc > info.LastWriteTimeUtc ? info.LastAccessTimeUtc : info.LastWriteTimeUtc;
                    if (used >= limit) continue;
                    info.Delete();
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            // The deepest first, so a directory that held only empty ones goes too.
            foreach (var dir in Directory.EnumerateDirectories(cache, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return removed;
    }

    private static CCompiler Zig() =>
        CCompiler.Locate(CCompilerKind.Zig)
        ?? throw new InvalidOperationException("zig is required to build the Lyric 5 runtime (tooling/zig-version names the version)");

    /// <summary>The runtime builds for every Tier 1 target with either collector — the own one
    /// compiled for macOS and Windows here — and a program
    /// links against each.</summary>
    [CrossTargetTheory]
    [InlineData(Collector.Boehm)]
    [InlineData(Collector.Immix)]
    public void The_runtime_archive_builds_for_every_tier_1_target(Collector gc)
    {
        var zig = Zig();
        foreach (var target in Target.Tier1)
        {
            var build = new CBuild(zig, target, BuildProfile.Of(Profile.Release) with { Gc = gc }, Cache);
            var archive = RuntimeLayout.BuildArchive(build, Root, Path.Combine(Cache, "lib"));
            Assert.True(new FileInfo(archive).Length > 0, $"{archive} is empty");

            // And a program links against it for that target (run only where the target is the host):
            // under Boehm its smoke test, which calls Boehm itself; under the own one a program of
            // every allocation's shape.
            var program = gc == Collector.Boehm ? "gc_smoke.c" : "alloc_shapes.c";
            var test = new CUnit(Path.Combine(Root, "runtime", "tests", program), [],
                [RuntimeLayout.IncludeDir(Root), Path.Combine(Root, "runtime", "third_party", "bdwgc", "include")]);
            var objects = build.Compile([test]);
            var exe = build.LinkExecutable([.. objects, archive],
                Path.Combine(Own, "bin", target.Triple, $"gc_smoke-{gc}" + target.ExecutableSuffix));
            Assert.True(File.Exists(exe), $"no executable for {target}");
        }
    }

    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void The_collector_smoke_runs_on_the_host(Profile profile)
    {
        // Boehm's own smoke test: it calls Boehm, kept to compare against
        var result = RunTest("gc_smoke", BuildProfile.Of(profile) with { Gc = Collector.Boehm });
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("gc ok\n", result.Stdout.Replace("\r\n", "\n"));
    }

    /// <summary>A Windows object names the file it was written to in its CodeView record
    /// (<c>S_OBJNAME</c>). Written to a temporary name, every compilation gave other bytes: the
    /// runtime's prebuilt archive and a <c>--lib</c> archive were never the same twice. The object
    /// names its own cached file instead.</summary>
    [CrossTargetFact]
    public void A_windows_object_names_its_cached_file()
    {
        var dir = TestDirectories.Fresh("lyric5-objname-");
        var source = Path.Combine(dir, "objname.c");
        File.WriteAllText(source, "int lyr_objname_probe(int x) { return x + 1; }\n");
        var build = new CBuild(Zig(), Target.Parse("x86_64-windows-gnu"), BuildProfile.Of(Profile.Debug), Path.Combine(dir, "cache"));
        var objectFile = build.Compile([new CUnit(source, [], [])])[0];
        var bytes = File.ReadAllBytes(objectFile);
        Assert.True(bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(Path.GetFileName(objectFile))) >= 0,
            $"{objectFile} does not name itself");
        Assert.True(bytes.AsSpan().IndexOf(".tmp"u8) < 0, $"{objectFile} names a temporary file");
    }

    /// <summary>On Windows <c>main</c> on the thread's stack has what it has as a task. The
    /// link asks for the main task's 8 MiB (<c>LYR_MAIN_TASK_STACK</c>); zig's default for a
    /// Windows image is 16 MiB (MSVC's 1 MiB), so a recursion went twice as deep on the thread as
    /// in a task. Read off the image's optional header, PE32+'s SizeOfStackReserve at 72.</summary>
    [Fact]
    public void A_programs_thread_stack_is_the_main_tasks_size_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var image = File.ReadAllBytes(BuildC([Path.Combine(Root, "runtime", "tests", "hello.c")], "hello-stack", Profile.Release, null));
        var coff = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(0x3C)) + 4;
        var optional = coff + 20;
        Assert.Equal(0x20B, BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(optional)));
        Assert.Equal(8UL * 1024 * 1024, BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(optional + 72)));
    }

    /// <param name="binary">The executable's own name in <c>bin/</c> when another test class
    /// links the same program: two classes run in parallel, and on Windows one linking the path
    /// the other is running fails with "Permission denied".</param>
    internal static ProcessRunner.Result RunTest(string name, BuildProfile profile, CCompiler? compiler = null, string[]? args = null, string? binary = null,
        string[]? defines = null) =>
        RunC(Path.Combine(Root, "runtime", "tests", name + ".c"), binary ?? name, profile, compiler, args, defines);

    /// <summary>The emitter's units as a program: written into the cache, built and run like a
    /// runtime test — with zig, or the compiler a sanitizer profile needs.</summary>
    internal static ProcessRunner.Result RunEmitted(IReadOnlyList<CEmitter.Unit> units, string name, BuildProfile profile,
        string[]? args = null, CCompiler? compiler = null) =>
        // Its own name in bin/: 'hello' is also a runtime test program, and two tests linking to
        // one path raced (seen on Windows).
        RunC(WriteUnits(units, name), "emitted-" + name, profile, compiler, args);

    /// <summary>The emitter's units built as <see cref="RunEmitted"/> builds them, and not run: the
    /// program's path, for a test that drives it itself — sends it signals.</summary>
    internal static string BuildEmitted(IReadOnlyList<CEmitter.Unit> units, string name, BuildProfile profile) =>
        BuildC(WriteUnits(units, name), "emitted-" + name, profile, null);

    /// <summary>A program of the runtime's tests built for <paramref name="profile"/> and not run:
    /// the archive it links and the C library zig links with it are then in the cache every
    /// native test of that profile reads.</summary>
    internal static string BuildTest(string name, BuildProfile profile, CCompiler? compiler = null) =>
        BuildC([Path.Combine(Root, "runtime", "tests", name + ".c")], name + "-warm", profile, compiler);

    /// <summary>Where <see cref="RunEmitted"/> put the program: to run it again, timed.</summary>
    internal static string EmittedBinary(string name, BuildProfile profile) =>
        Path.Combine(BinDir(profile), "emitted-" + name + Target.Host.ExecutableSuffix);

    /// <summary>Where a profile's programs go: one directory per profile and collector, so a
    /// program built under Boehm and the same one under the own collector never
    /// overwrite each other.</summary>
    private static string BinDir(BuildProfile profile) =>
        Path.Combine(Own, "bin", Target.Host.Triple,
            profile.Name + (profile.Gc == Collector.Boehm ? "" : "-immix") + (profile.GcVerify ? "-verify" : ""));

    /// <summary>One file per unit under <c>emitted/&lt;name&gt;/</c>, the module's first.</summary>
    private static string[] WriteUnits(IReadOnlyList<CEmitter.Unit> units, string name)
    {
        var dir = Path.Combine(Own, "emitted", name);
        Directory.CreateDirectory(dir);
        var paths = new string[units.Count];
        for (var i = 0; i < units.Count; i++)
        {
            paths[i] = Path.Combine(dir, $"u{i}.c");
            File.WriteAllText(paths[i], units[i].Text);
        }
        return paths;
    }

    /// <summary>
    /// The emitter's C under a test harness instead of <c>lyr_run_main</c>: the program is
    /// compiled with <c>lyr_run_main</c> renamed to <c>lyr_test_run_main</c>, which the harness
    /// (a file under <c>tests/Lyric5.Tests/harness</c>) defines — so a test starts the runtime
    /// its own way, under a heap limit for one, without the emitter knowing.
    /// </summary>
    internal static ProcessRunner.Result RunEmittedUnder(string harness, IReadOnlyList<CEmitter.Unit> units, string name, BuildProfile profile) =>
        RunC(WriteUnits(units, $"{name}-{harness}"), $"emitted-{name}-{harness}", profile, null, null,
            ["lyr_run_main=lyr_test_run_main"], Path.Combine(Root, "tests", "Lyric5.Tests", "harness", harness + ".c"));

    private static ProcessRunner.Result RunC(string source, string name, BuildProfile profile, CCompiler? compiler, string[]? args,
        string[]? defines = null, string? beside = null) =>
        RunC([source], name, profile, compiler, args, defines, beside);

    private static ProcessRunner.Result RunC(string[] sources, string name, BuildProfile profile, CCompiler? compiler, string[]? args,
        string[]? defines = null, string? beside = null) =>
        ProcessRunner.Run(BuildC(sources, name, profile, compiler, defines, beside), args ?? [], TimeSpan.FromMinutes(2));

    private static string BuildC(string[] sources, string name, BuildProfile profile, CCompiler? compiler,
        string[]? defines = null, string? beside = null)
    {
        var build = new CBuild(compiler ?? Zig(), Target.Host, profile, Cache);
        var archive = RuntimeLayout.BuildArchive(build, Root, Path.Combine(Cache, "lib"));
        string[] includes = [RuntimeLayout.IncludeDir(Root), Path.Combine(Root, "runtime", "third_party", "bdwgc", "include")];
        var units = sources.Select(source => new CUnit(source, defines ?? [], includes)).ToList();
        if (beside is not null) units.Add(new CUnit(beside, [], includes));
        var objects = build.Compile(units);
        return build.LinkExecutable([.. objects, archive], Path.Combine(BinDir(profile), name + Target.Host.ExecutableSuffix));
    }
}
