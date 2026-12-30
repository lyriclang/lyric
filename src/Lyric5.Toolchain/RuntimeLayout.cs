namespace Lyric5.Toolchain;

/// <summary>
/// What the Lyric 5 runtime is made of, per target and collector: the runtime's own sources under
/// <c>runtime/src</c> with the collector the build asks for — its own (<c>gc_immix.c</c>)
/// or the vendored Boehm collector with its binding
/// (<c>gc_boehm.c</c>), kept to compare against.
/// </summary>
public static class RuntimeLayout
{
    /// <summary>The repository root: the nearest directory upward that holds <c>runtime/include/lyr</c>.</summary>
    public static string FindRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "runtime", "include", "lyr"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException($"no runtime/include/lyr above {start}");
    }

    public static string IncludeDir(string root) => Path.Combine(root, "runtime", "include");

    private static string BdwgcDir(string root) => Path.Combine(root, "runtime", "third_party", "bdwgc");

    private static string LibbacktraceDir(string root) => Path.Combine(root, "runtime", "third_party", "libbacktrace");

    private static string BacktraceConfigDir(string root) => Path.Combine(root, "runtime", "src", "backtrace_config");

    /// <summary>musl's double math functions: exp, log, pow, the trigonometric
    /// and hyperbolic ones, cbrt and hypot, under the runtime's prefix (lyr_names.h), so every
    /// tier-1 target computes the same bits as the compiler's own port of them (Libm.cs).</summary>
    private static string MuslMathDir(string root) => Path.Combine(root, "runtime", "third_party", "musl-math");

    /// <summary>
    /// The libbacktrace files a target needs (panic backtraces): the DWARF reader, the
    /// reader for the target's executable format, and mapped file access. Windows has none: the
    /// runtime names its frames through DbgHelp there, because zig cc writes PDB, not DWARF.
    /// </summary>
    public static IReadOnlyList<string> LibbacktraceSources(Target target)
    {
        string[] common = ["backtrace.c", "simple.c", "dwarf.c", "fileline.c", "posix.c", "print.c", "sort.c", "state.c", "mmap.c", "mmapio.c"];
        return target.Os switch
        {
            TargetOs.Linux => [.. common, "elf.c"],
            TargetOs.MacOs => [.. common, "macho.c"],
            _ => [],
        };
    }

    /// <summary>
    /// The collector's configuration. Threads from the start; C11 atomics instead of
    /// libatomic_ops; every interior pointer keeps its object alive, because views point into
    /// strings and arrays; no executable heap.
    /// </summary>
    public static IReadOnlyList<string> CollectorDefines(Target target)
    {
        var defines = new List<string>
        {
            "GC_THREADS",
            "GC_BUILTIN_ATOMIC",
            "ALL_INTERIOR_POINTERS",
            "NO_EXECUTE_PERMISSION",
            "GC_NO_THREAD_REDIRECTS",
        };
        if (target.Os == TargetOs.Windows) defines.Add("GC_NOT_DLL");
        if (target.Os == TargetOs.Linux) defines.Add("_GNU_SOURCE");
        return defines;
    }

    public static IReadOnlyList<CUnit> Units(string root, CCompilerKind compiler, Target target, Collector gc)
    {
        // Where the toolchain lies is no part of what it builds.
        var map = $"-ffile-prefix-map={Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))}=lyric";
        var bdwgc = BdwgcDir(root);
        var bdwgcInclude = Path.Combine(bdwgc, "include");
        var units = new List<CUnit>();
        if (gc == Collector.Boehm)
        {
            // The amalgamation compiles the whole collector as one unit. Third-party code: its own
            // warnings are not ours to fix, and it is never instrumented (it reads memory it does
            // not own, on purpose — that is what a conservative scan is). Not under TSan either:
            // instrumented, it switches to its TSan mode, whose mutex is a place where TSan does
            // NOT deliver the collector's stop signal — measured, 31 of 32 stressed runs aborted.
            units.Add(new(Path.Combine(bdwgc, "extra", "gc.c"), CollectorDefines(target), [bdwgcInclude],
                Instrument: false, ExtraFlags: ["-w", "-std=gnu11", map]));
        }

        // Third-party as well, and uninstrumented for the same reason as the collector: its readers
        // walk the executable's own bytes in ways a sanitizer has no business judging.
        var libbacktrace = LibbacktraceDir(root);
        foreach (var file in LibbacktraceSources(target))
        {
            units.Add(new CUnit(Path.Combine(libbacktrace, file), [], [BacktraceConfigDir(root), libbacktrace],
                Instrument: false, ExtraFlags: ["-w", "-std=gnu11", map]));
        }

        // Third-party too; compiled without contraction and without fast math: a fused multiply-add
        // or a reassociation would change the bits, and the bits are the contract.
        var musl = MuslMathDir(root);
        foreach (var source in Directory.EnumerateFiles(musl, "*.c").Order(StringComparer.Ordinal))
        {
            units.Add(new CUnit(source, [], [musl], Instrument: false,
                ExtraFlags: ["-w", "-std=gnu11", "-ffp-contract=off", "-fno-fast-math", map]));
        }

        // The runtime's own sources, with one collector's binding: the other one is left out.
        var own = Path.Combine(root, "runtime", "src");
        var runtimeDefines = gc == Collector.Boehm
            ? CollectorDefines(target).Where(d => d is "GC_THREADS" or "GC_NOT_DLL" or "GC_NO_THREAD_REDIRECTS").ToList()
            : [];
        var leftOut = gc == Collector.Boehm ? "gc_immix.c" : "gc_boehm.c";
        IReadOnlyList<string> includes = gc == Collector.Boehm ? [IncludeDir(root), bdwgcInclude, libbacktrace] : [IncludeDir(root), libbacktrace];
        foreach (var source in Directory.EnumerateFiles(own, "*.c").Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(source) == leftOut) continue;
            if (Path.GetFileName(source) == MemoryFunctions)
            {
                // Its flags come after the profile's: never turned back into calls of themselves,
                // optimized in a debug build too, and machine code even under LTO, so that the
                // linker has the symbols before it asks zig's compiler_rt.
                if (compiler == CCompilerKind.Zig && NeedsMemoryFunctions(target))
                    units.Add(new CUnit(source, [], includes, Instrument: false,
                        ExtraFlags: ["-Wall", "-Wextra", "-fno-builtin", "-O2", "-fno-lto", map]));
                continue;
            }
            units.Add(new CUnit(source, runtimeDefines, includes, ExtraFlags: ["-Wall", "-Wextra", map]));
        }
        return units;
    }

    /// <summary>The runtime's own <c>memset</c> and <c>memcmp</c>.</summary>
    public const string MemoryFunctions = "mem.c";

    /// <summary>Where zig links its compiler_rt's <c>memset</c> and <c>memcmp</c>, which work byte by
    /// byte: Windows and musl. With glibc and on macOS the system's are linked.</summary>
    public static bool NeedsMemoryFunctions(Target target) =>
        target.Os == TargetOs.Windows || target.Triple.EndsWith("-musl", StringComparison.Ordinal);

    public static IReadOnlyList<string> SharedLinkage(Target target) => target.Os == TargetOs.Windows
        ? ["-DLYR_BUILDING_RUNTIME_SHARED"]
        : ["-fPIC", "-fvisibility=hidden", "-DLYR_BUILDING_RUNTIME_SHARED"];

    public static string SharedLibraryName(Target target) => target.Os switch
    {
        TargetOs.Windows => "lyric.dll",
        TargetOs.MacOs => "liblyric.dylib",
        _ => "liblyric.so",
    };

    /// <summary>
    /// Builds the runtime archive for the build's target and profile and returns its path — under
    /// <c>&lt;outputDir&gt;/&lt;triple&gt;/&lt;profile&gt;/</c>, named <c>liblyr-&lt;key&gt;.a</c> by its content
    /// (<see cref="CBuild.Archive"/>).
    /// </summary>
    public static string BuildArchive(CBuild build, string root, string outputDir)
    {
        var objects = build.Compile(Units(root, build.Compiler.Kind, build.Target, build.Profile.Gc));
        return build.Archive(objects, Path.Combine(outputDir, build.Target.Triple, build.Profile.Name, "liblyr.a"));
    }

    /// <summary>
    /// Builds the shared runtime (<c>liblyric.so</c> / <c>liblyric.dylib</c> / <c>lyric.dll</c> +
    /// <c>lyric.lib</c>) for the build's target and profile and returns its path.
    /// </summary>
    public static string BuildShared(CBuild build, string root, string outputDir)
    {
        var rtProfile = build.Profile with { Runtime = RuntimeLinkage.Static, Linkage = SharedLinkage(build.Target) };
        var sharedBuild = new CBuild(build.Compiler, build.Target, rtProfile, Path.GetDirectoryName(build.Archive(Array.Empty<string>(), Path.Combine(outputDir, build.Target.Triple, build.Profile.Name, "tmp.a")))!);
        var objects = sharedBuild.Compile(Units(root, build.Compiler.Kind, build.Target, rtProfile.Gc));
        var output = Path.Combine(outputDir, build.Target.Triple, rtProfile.Name, SharedLibraryName(build.Target));
        return sharedBuild.LinkShared(objects, output);
    }
}
