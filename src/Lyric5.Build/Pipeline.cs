using System.Security.Cryptography;
using System.Text;
using Lyric.Compiler;
using Lyric.Core;
using Lyric.Ir;
using Lyric5.Compiler;
using Lyric5.Toolchain;

namespace Lyric5.Build;

/// <summary>What a build is asked for: the project, the profile, the target, the C compiler, and
/// the toolchain version every cache key carries.</summary>
public sealed record BuildRequest(Project Project, BuildProfile Profile, Target Target, CCompiler Compiler, string ToolchainVersion)
{
    /// <summary>Whether the build prunes <c>out/cache</c> when it succeeds (<see cref="BuildCache"/>):
    /// not a doc-test's, of which one run builds many.</summary>
    public bool Prune { get; init; } = true;

    /// <summary>The front end kept between builds of one process (<c>build --watch</c>): a build goes on from
    /// its model where the edits since allow it. <c>null</c>: every build checks the program anew.</summary>
    public CarriedProgram? Carried { get; init; }

    /// <summary>What stands between the program's name and its extension: <c>run --watch</c> links the next program
    /// beside the one that is running, which a system will not let a linker overwrite.</summary>
    public string ExecutableSuffix { get; init; } = "";
}

/// <summary>
/// From a <c>.lyr</c> to a binary: the front end, the subset gate, the C
/// emitter, the runtime archive, the C compiler, the linker — each step behind a content key, so
/// an unchanged program compiles nothing twice. Diagnostics go to <c>error</c>;
/// the exit codes are the driver's: 1 for a program the compiler refuses, 2 for a build
/// that could not run at all.
/// </summary>
public static class Pipeline
{
    /// <summary>How much C a unit holds before it is cut; <c>LYRIC_PART_BUDGET</c> makes it
    /// small, so a test cuts a small program.</summary>
    private static int PartBudget =>
        int.TryParse(Environment.GetEnvironmentVariable("LYRIC_PART_BUDGET"), out var budget) && budget > 0
            ? budget : CEmitter.ModulePartBudget;

    /// <summary>Where <c>lyric5</c> finds the seed of the Lyric 5 standard library: beside itself.</summary>
    public static string StdlibRoot => Path.Combine(AppContext.BaseDirectory, "stdlib5");

    /// <summary>A target and a profile as the compile-time interpreter answers them: a
    /// profile is a debug one where it descends from the built-in <c>debug</c>, as the default does.</summary>
    internal static Lyric.Ir.Interp.BuildFacts FactsOf(Target target, BuildProfile? profile) =>
        Lyric.Ir.Interp.BuildFacts.Of(target.Os switch
        {
            TargetOs.Linux => "linux",
            TargetOs.MacOs => "macos",
            TargetOs.Windows => "windows",
            _ => "other",
        }, target.Arch, (profile?.Base ?? Lyric5.Toolchain.Profile.Debug) == Lyric5.Toolchain.Profile.Debug,
            profile?.Name ?? "debug");

    /// <summary>The version the toolchain claims — three numbers, no dev stamp —, which a
    /// <c>@Deprecated</c>'s <c>until</c> comes due against: it falls due on the branch
    /// that raises the version, before the tag exists.</summary>
    internal static string ClaimedVersion { get; } =
        typeof(Pipeline).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "5.0.0";

    /// <summary>Where a binary's names lie: beside it, <c>app.lyric-names</c> — a line per function,
    /// its C name, a tab and its Lyric name.</summary>
    public static string NamesOf(string executable) => executable + ".lyric-names";

    /// <summary>The front end and the gate on a project's source: the IR, or <c>null</c> after
    /// reporting. A profile that denies warnings fails a compilation that warns. The IR
    /// optimizer — inlining, scalar replacement, devirtualization — runs where the profile
    /// optimizes C at <c>-O2</c> and above: release, and a profile of the
    /// manifest's that asks as much; debug and the sanitizers' profiles see the code as written.</summary>
    public static CompileResult? Compile(Project project, TextWriter error, BuildProfile? profile = null, Target? target = null) =>
        Compile(project, error, null, profile, target);

    /// <summary>As above, the front end's phases said as status lines (spec 14 §1.1).</summary>
    private static CompileResult? CompileSaying(Project project, TextWriter error, BuildProfile? profile, Target? target)
    {
        using var phases = new StatusProgress();
        return Compile(project, error, phases, profile, target);
    }

    private static CompileResult? Compile(Project project, TextWriter error, StatusProgress? phases, BuildProfile? profile, Target? target) =>
        Judge(SourceCompiler.Lower(SourceOf(project), OptionsFor(project, profile, target) with { Progress = phases }), error, phases);

    /// <summary>What a build does with what the front end gave: its findings said, the subset gate; <c>null</c> for a program that is refused.</summary>
    internal static CompileResult? Judge(CompileResult result, TextWriter error, StatusProgress? phases)
    {
        phases?.Dispose();
        ReportProfile(result);
        BuildStatus.Warned(phases is null ? 0 : result.Diagnostics.UnsaidWarnings(Lyric.Core.Rendering.RenderStyle.Current));
        if (!result.Render(error) || result.Ir is null) return null;
        if (SubsetGate.Check(result.Ir, result.Diagnostics)) return result;
        result.Diagnostics.RenderText(error);
        return null;
    }

    /// <summary><c>lyric expand</c>: the program's entry module after its macros'
    /// expansion, as source on <paramref name="output"/> - the results in the sites' places, the
    /// rest as written, in the formatter's form; a program without a site prints as it is. The
    /// program is resolved and expanded, not checked: what the expansion needs is reported, the
    /// rest is <c>build</c>'s.</summary>
    public static int Expand(Project project, TextWriter output, TextWriter error, BuildProfile? profile = null, Target? target = null)
    {
        // the scripts first, for gen/, as an emission does
        if (CCompiler.Locate() is { } compiler)
        {
            var (ran, _) = BuildScripts.Run(project, Target.Host, profile ?? BuildProfile.Of(Lyric5.Toolchain.Profile.Debug), compiler,
                ScriptVersion, error);
            if (ran != 0) return ran;
        }
        var result = SourceCompiler.Expand(SourceOf(project), OptionsFor(project, profile, target));
        if (!result.Render(error) || result.Expanded is null) return 1;
        output.WriteLine(Lyric.Formatting.AstFormatter.FormatDeclarations(result.Expanded.Declarations));
        return 0;
    }

    /// <summary>What <c>--timings</c> reads of a front-end run.</summary>
    internal static void ReportProfile(CompileResult result)
    {
        if (result.Profile is { } profile)
            BuildStatus.Profile(profile.Phases, profile.Modules.Select(m => (m.Module, m.Parse, m.Check)), profile.ModulesChecked);
    }

    internal static ScriptSource SourceOf(Project project) =>
        project.EntryText is { } text
            ? ScriptSource.FromText(project.Module, text, project.EntryPath)
            : ScriptSource.FromDisk(project.Source, project.Module);

    internal static CompilerOptions OptionsFor(Project project, BuildProfile? profile, Target? target)
    {
        // A package's modules by their paths, a single file with std alone.
        return new CompilerOptions
        {
            StdlibRoot = StdlibRoot, PackageRoots = project.PackageRoots,
            EmbedMissing = EmbedMissing(project.Graph),
            PackageDependencies = project.DeclaredDependencies,
            PackageTestRoots = project.TestRoot is { } tests ? new Dictionary<string, string> { [project.Name] = tests } : null,
            PackageGenRoots = GenRoots(project),
            PackageBindingRoots = Bindings.Roots(project, target),
            Optimize = profile is { Opt: >= 2 },
            // 'comptime' computes as the binary would, each site within the root
            // manifest's budget
            OverflowChecks = profile?.OverflowChecks ?? true,
            ComptimeBudget = project.Manifest?.ComptimeBudget ?? Lyric.Ir.Interp.ComptimeEvaluator.DefaultBudget,
            // '@callerFile' names a source as the binary's backtrace does
            PlaceNames = Places(project),
            ToolchainVersion = ClaimedVersion,
            LintLevels = LintLevelsOf(project.LintLevels, project.Name, profile), RootPackage = project.Name,
            WarnDeps = project.LintArgs.WarnDeps,
            // what 'target' and 'profile' hold: the build's, a cross-build's target
            Build = FactsOf(target ?? Target.Host, profile),
            Library = project.Library is not null,
        };
    }

    /// <summary>The program's C as <c>--emit c</c> writes it in the debug profile, with the standard
    /// library read from <paramref name="stdlibRoot"/> and no build script run: in the caller's
    /// process, for a check that compares two versions of std. <c>null</c> where the program does
    /// not compile; its findings go to <paramref name="error"/>.</summary>
    public static string? EmitC(Project project, string stdlibRoot, TextWriter error)
    {
        var result = SourceCompiler.Lower(SourceOf(project), OptionsFor(project, null, null) with { StdlibRoot = stdlibRoot });
        if (!result.Render(error) || result.Ir is null) return null;
        if (!SubsetGate.Check(result.Ir, result.Diagnostics))
        {
            result.Diagnostics.RenderText(error);
            return null;
        }
        return CEmitter.Join(CEmitter.Emit(result.Ir, result.Sources, stdlibRoot, overflowChecks: true));
    }

    /// <summary><c>--emit ir</c> and <c>--emit c</c>: the text on <c>output</c>, the C as the
    /// profile has it emitted.</summary>
    public static int Emit(Project project, string what, TextWriter output, TextWriter error, BuildProfile? profile = null,
        Target? target = null)
    {
        // the scripts first, for gen/; their C is the build's, not the emission's
        if (CCompiler.Locate() is { } compiler)
        {
            var (ran, _) = BuildScripts.Run(project, Target.Host, profile ?? BuildProfile.Of(Lyric5.Toolchain.Profile.Debug), compiler,
                ScriptVersion, error);
            if (ran != 0) return ran;
        }
        var result = Compile(project, error, profile, target);
        if (result is null) return 1;
        output.Write(what == "ir"
            ? IrPrinter.Dump(result.Ir!)
            : CEmitter.Join(CEmitter.Emit(result.Ir!, result.Sources, StdlibRoot, profile?.OverflowChecks ?? true, profile is { Opt: >= 1 })));
        return 0;
    }

    /// <summary>
    /// Why <c>embed</c> found no file, where the graph says: the file lies in a package read from
    /// git, and its path is not in that package's content (<see cref="PackageContent"/>), which is
    /// all a package from git holds — the repository may well have it. <c>null</c> elsewhere: a file
    /// of a package on disk is there or not.
    /// </summary>
    internal static Func<string, string?>? EmbedMissing(PackageGraph? graph) => graph is null || graph.Revisions.Count == 0 ? null : full =>
    {
        foreach (var (name, manifest) in graph.Packages)
        {
            if (!graph.Revisions.ContainsKey(name)) continue;
            var root = Path.GetDirectoryName(Path.GetFullPath(manifest.File))!;
            var relative = Path.GetRelativePath(root, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) continue;
            relative = relative.Replace('\\', '/');
            return PackageContent.Holds(manifest, relative) ? null
                : $"the package '{name}' comes from git, which holds its package content alone, and '{relative}' is not part of it — "
                  + "its [package] include names what it holds, by default lyric.toml, src/, native/, build.lyr, README* and LICENSE*";
        }
        return null;
    };

    /// <summary>
    /// The packages' lint levels for a build under <paramref name="profile"/>: a profile that denies
    /// warnings — <c>denyWarnings</c>, <c>--deny-warnings</c> — is <c>-D warnings</c> for the root
    /// package, in front of the command line's own (spec 16 §5): each warning is an error, and its
    /// note names the profile.
    /// </summary>
    internal static IReadOnlyDictionary<string, LintSettings> LintLevelsOf(IReadOnlyDictionary<string, LintSettings> levels,
        string root, BuildProfile? profile)
    {
        if (profile is not { DenyWarnings: true }) return levels;
        var denied = new Dictionary<string, LintSettings>(levels, StringComparer.Ordinal);
        var own = levels.GetValueOrDefault(root) ?? LintSettings.Default;
        denied[root] = new LintSettings(
            [new LintSettings.Rule(DiagnosticCatalog.AllLints, LintLevel.Deny, $"denyWarnings of the profile '{profile.Name}'"), .. own.CommandLine],
            own.Manifest);
        return denied;
    }

    /// <summary>A program as its status line names it: <c>app v0.1.0 (src/main.lyr)</c>.</summary>
    public static string Described(Project project) =>
        $"{project.BinaryName}{(project.Manifest is { } manifest ? " v" + manifest.Version : "")} ({Shown(project.Source)})";

    /// <summary>What <c>-v</c> says beside the program: the packages it is built of, <c>std</c> too.</summary>
    private static void SayPackages(Project project, string toolchainVersion)
    {
        BuildStatus.SayVerbose("Package", $"std v{toolchainVersion}");
        if (project.Graph is not { } graph) return;
        foreach (var (name, package) in graph.Packages.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (package.Root != project.Root)
                BuildStatus.SayVerbose("Package", $"{name} v{package.Version} ({Shown(package.Root)})");
    }

    /// <summary>A path as the status lines and the diagnostics say it.</summary>
    public static string Shown(string path) => Lyric.Core.Rendering.RenderStyle.Current.Display(path);

    /// <summary>The binary's path, or the exit code of the failure.</summary>
    public static (int Exit, string? Executable) Build(BuildRequest request, TextWriter error) => Build(request, error, null);

    /// <summary>
    /// <c>build --lib</c>: the library's path, or the exit code of the failure, and what a C program
    /// links beside a static library, after it, as a C compiler's arguments (spec 13 §4 rule 9) — the
    /// shared libraries of the packages where they lie beside it, the libraries by name and their
    /// directories, the flags and frameworks, the runtime's. Empty for a shared library, which is
    /// linked against them itself.
    /// </summary>
    public static (int Exit, string? Library, IReadOnlyList<string> LinkArgs) BuildLibrary(BuildRequest request, TextWriter error)
    {
        var linkArgs = new List<string>();
        var (exit, built) = Build(request, error, linkArgs);
        return (exit, built, linkArgs);
    }

    /// <summary>The build cache directory for <paramref name="project"/>: staged locally under
    /// <see cref="UserCache.Root"/> when the project lies on a UNC share.</summary>
    public static string BuildCacheDir(Project project) => UserCache.StageDir(project.CacheDir);

    private static (int Exit, string? Executable) Build(BuildRequest request, TextWriter error, List<string>? linkArgs)
    {
        var project = request.Project;
        // One build at a time writes into out/; a second one waits here.
        using var held = OutLock.Take(project.OutDir, error);
        var cacheDir = BuildCacheDir(project);
        Directory.CreateDirectory(cacheDir);

        // The packages' build scripts before anything is compiled: what they write into
        // gen/ is a source of the program, what they ask is the build's.
        var (scripted, directives) = BuildScripts.Run(project, request.Target, request.Profile, request.Compiler,
            request.ToolchainVersion, error);
        if (directives is null) return (scripted, null);

        // The C, keyed by the sources, the toolchain and the compiler that emits it: the same
        // program emits the same C, so the front end runs only for a program that changed. The
        // module's unit is named by that key; a generic instance's unit by its own content,
        // under 'units/', where nothing else changes — so its object survives every edit that
        // leaves the instance alone. The list of units is written last: its presence says the C is
        // complete.
        // The C is the profile's too where the profile changes it: without overflow checks the
        // arithmetic wraps.
        // And what decides the findings is part of it: a build that is up to date runs no
        // front end and says nothing, so '-D warnings' after a plain build would pass on the plain
        // build's C — the command line's lint levels, '--warn-deps' and the profile's denyWarnings.
        // What 'target' and 'profile' hold changes the C as much: a 'comptime if (profile.debug)'
        // chooses, and a release build after a debug one took the debug build's choice. And the
        // optimizer runs over the IR from opt 2 on, before the C is written.
        var key = Key(SourcesKey(project), request.ToolchainVersion, CEmitter.Version, CompilerIdentity,
            request.Profile.OverflowChecks ? "checked" : "wrapping",
            project.LintArgs.Fingerprint, request.Profile.DenyWarnings ? "deny-warnings" : "",
            FactsOf(request.Target, request.Profile).ToString(),
            request.Profile.Opt >= 2 ? "optimized" : request.Profile.Opt >= 1 ? "opt1" : "");
        var manifest = Path.Combine(cacheDir, $"{project.BinaryName}-{key}.units");
        // What 'embed' read is an input the key cannot name before the front
        // end runs: the list beside the units says which, and a file that changed sends the
        // program through the front end again — into a unit named by what it read.
        var embeds = manifest + ".embeds";
        var hdrRecord = manifest + ".hdr";
        var shownRecord = manifest + ".shown";
        if (File.Exists(manifest) && (!EmbedsHold(embeds) || !File.Exists(hdrRecord)
            || !File.Exists(Path.Combine(File.ReadAllText(hdrRecord).Trim(), "prog.h"))
            || !File.ReadAllLines(manifest).Where(line => line.Length > 0).All(File.Exists)))
            File.Delete(manifest);
        // What the front end said is kept beside the units and said again by a build that finds
        // them: an up-to-date build says the warnings the one that made it said.
        var said = manifest + ".said";
        // The C name of each function and type and the Lyric one it stands for, beside the binary:
        // what a debugger shows a frame and a value as (lyric dap, lyric.lldbinit) — the C name is
        // not read back, '.' and '_' are both '_' in it.
        var names = manifest + ".names";
        // A library's header: the runtime's API, the types its exports name, its exports.
        var header = manifest + ".h";
        List<string> sources;
        string hdrDir;
        var shownMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(manifest))
        {
            DiagnosticStore.Replay(said, error);
            sources = File.ReadAllLines(manifest).Where(line => line.Length > 0).ToList();
            hdrDir = File.ReadAllText(hdrRecord).Trim();
            if (File.Exists(shownRecord))
                foreach (var line in File.ReadAllLines(shownRecord))
                {
                    var tab = line.IndexOf('\t');
                    if (tab > 0) shownMap[line[..tab]] = line[(tab + 1)..];
                }
        }
        else
        {
            BuildStatus.Say("Compiling", Described(project));
            SayPackages(project, request.ToolchainVersion);
            if (EmitC(request, error, cacheDir, manifest, shownMap) is not { } emitted) return (1, null);
            (sources, hdrDir) = emitted;
            // the program and its C are garbage now, and what follows takes long
            FrontEndMemory.Release();
        }

        LinkSite? site = null;
        try
        {
            var useSharedRuntime = request.Profile.Runtime == RuntimeLinkage.Shared || project.Library == LibraryKind.Shared;
            var baseProfile = useSharedRuntime ? request.Profile with { Runtime = RuntimeLinkage.Shared } : request.Profile;
            // a library's code, the runtime's too, as a library's must be (LinkageOf)
            var profile = project.Library is { } kind ? baseProfile with { Linkage = LinkageOf(kind, request.Target) } : baseProfile;
            var sharedRt = useSharedRuntime
                ? RuntimeArchive.ForShared(request.Compiler, request.Target, baseProfile, request.ToolchainVersion)
                : null;
            var archive = sharedRt is not null
                ? sharedRt.Linked
                : RuntimeArchive.For(request.Compiler, request.Target, profile, request.ToolchainVersion);
            // what fails from here on is the C side's, at no declaration of the program
            Lyric.Core.CompilerPosition.End();
            var build = new CBuild(request.Compiler, request.Target, profile, cacheDir)
            {
                Limit = project.Manifest?.CcTimeout ?? CBuild.DefaultLimit,
                LinkLimit = project.Manifest?.LinkTimeout ?? CBuild.DefaultLimit,
            };
            var runtimeRoot = RuntimeArchive.SourceRoot()!;
            // The program's units carry what the profile asks of the program alone (fast-math), and
            // every unit names its paths by the packages' names, not by where they lie.
            var paths = PathMaps(project, runtimeRoot);
            var runtimeInclude = RuntimeLayout.IncludeDir(runtimeRoot);
            var units = sources.Select(path =>
            {
                var fileName = Path.GetFileName(path);
                var isInst = fileName.StartsWith("inst-", StringComparison.Ordinal);
                // std's own flags stand behind the program's, so its level wins
                var std = fileName.StartsWith("mod-std-", StringComparison.Ordinal) || fileName.StartsWith("inst-std-", StringComparison.Ordinal);
                return new CUnit(path, [], isInst ? [runtimeInclude] : [runtimeInclude, hdrDir],
                    ExtraFlags: [.. profile.ProgramFlags, .. paths, .. std ? profile.StdFlags : []])
                {
                    Shown = isInst
                        ? $"{project.BinaryName} (a generic instance)"
                        : shownMap.GetValueOrDefault(path, project.BinaryName),
                };
            }).ToList();
            // A program built for more than the baseline asks its CPU first: without that, one
            // that lacks an instruction ends at it with 'illegal instruction'.
            if (request.Target.Arch == "x86_64" && TargetCpus.Level(profile.TargetCpu) is > 1 and var level)
            {
                var check = Path.Combine(cacheDir, $"cpu-check-{profile.TargetCpu}.c");
                var text = TargetCpus.CheckSource(profile.TargetCpu, level);
                if (!File.Exists(check) || File.ReadAllText(check) != text) File.WriteAllText(check, text);
                sources.Add(check);
                // the first object of the link: where a priority does not order constructors across
                // objects (Mach-O), the order of the link does
                units.Insert(0, new CUnit(check, [], [], Instrument: false, ExtraFlags: paths) { Baseline = true, Shown = "the CPU check" });
            }
            NativeLink? read;
            try { read = Native(project, request.Target, paths, RuntimeLayout.IncludeDir(runtimeRoot), directives, error); }
            catch (ManifestException refused)
            {
                // a source tree that cannot be read, or is not what its hash or the lock says
                Say.Manifest(error, refused);
                return (refused.Exit, null);
            }
            catch (NativeRefusal refused)
            {
                // what only the host has, asked for another target; pkg-config missing or not knowing a name
                Say.Error(error, refused.Code, refused.Message);
                return (refused.Exit, null);
            }
            if (read is not { } native) return (1, null);
            var libraries = native.Libraries;
            var objects = build.Compile([.. units, .. native.Units], project.BinaryName);
            // what of out/cache this build stands on, for the prune after it
            List<string> used = [manifest, embeds, said, names, header, hdrRecord, shownRecord,
                Path.Combine(hdrDir, "prog.h"), .. sources, .. objects, .. native.Archives, .. native.Dylibs.Select(d => d.Linked)];
            void Keep()
            {
                BuildCache.Keep(cacheDir, used, request.Prune);
            }
            // whose each input of the link is, for a link that fails (spec 15 §5.2 rule 12)
            var owners = new Dictionary<string, string>(native.FileOwners) { [archive] = "the runtime" };
            for (var i = 0; i < objects.Count; i++) owners[objects[i]] = i < units.Count ? "the program" : native.UnitOwners[i - units.Count];
            site = new LinkSite(owners, native.LibraryOrigins, native.FrameworkOrigins);
            var linkPaths = new LinkPaths([.. directives.SearchDirs, .. native.SearchDirs],
                OwnDirFirst: native.Beside.Count > 0 || useSharedRuntime,
                Args: native.Args, Frameworks: native.Frameworks);
            var beside = sharedRt is not null ? native.Beside.Append(sharedRt.RuntimeFile).ToList() : native.Beside;
            // The packages' archives and shared libraries after the objects that call them, by their
            // paths; the runtime after them all, which their C may call through lyric.h.
            string[] prebuilt = [.. native.Archives, .. native.Dylibs.Select(d => d.Linked)];
            if (project.Library is { } libraryKind)
            {
                // The archive holds the runtime and the packages' archives too: a C program links one
                // file and what the build says beside it (spec 13 §4 rule 9). A shared library is
                // linked against all of it itself.
                var file = project.LibraryFile(profile, request.Target);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var step = BuildStatus.Begin(libraryKind == LibraryKind.Static ? "Archiving" : "Linking", Shown(file));
                if (libraryKind == LibraryKind.Static)
                {
                    var runtime = RuntimeArchive.Objects(request.Compiler, request.Target, profile, request.ToolchainVersion);
                    var archived = build.Archive([.. objects, .. runtime], Path.Combine(cacheDir, "lib", $"lib{project.Name}.a"), native.Archives);
                    used.Add(archived);
                    File.Copy(archived, file, overwrite: true);
                }
                else build.LinkShared([.. objects, .. prebuilt, archive], file, libraries, linkPaths);
                File.Copy(header, project.HeaderFile(profile, request.Target), overwrite: true);
                // what the library needs when it runs lies beside it, as beside a program; beside an
                // archive also what a C program links a shared library by, its import library on Windows
                PutBeside(beside, file);
                if (libraryKind != LibraryKind.Static && sharedRt?.ImportLibrary is { } rtImport)
                    PutBeside([rtImport], file);
                if (libraryKind == LibraryKind.Static)
                {
                    PutBeside([.. native.Dylibs.Select(d => d.ImportLibrary).OfType<string>()], file);
                    var dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
                    linkArgs?.AddRange([
                        .. native.Dylibs.Select(d => Path.Combine(dir, Path.GetFileName(d.Linked))),
                        .. linkPaths.SearchDirs.Select(d => "-L" + d),
                        .. libraries.Select(l => "-l" + l),
                        .. native.Args,
                        .. native.Frameworks.SelectMany(f => new[] { "-framework", f }),
                        .. build.RuntimeLinkArgs]);
                }
                Keep();
                return (0, file);
            }
            var executable = Suffixed(project.Executable(profile, request.Target), request.ExecutableSuffix);
            // console = false: a Windows program of the other subsystem; no other system has the question
            if (project.Window && request.Target.Os == TargetOs.Windows)
                linkPaths = linkPaths with { Args = [.. linkPaths.Args ?? [], "-Wl,--subsystem,windows"] };
            string[] inputs = [.. objects, .. prebuilt, archive];
            var record = Path.Combine(cacheDir, $"{project.BinaryName}-{Key(executable)}.link");
            // a prebuilt file is held by its bytes: one replaced under the same time is a new link
            var prebuiltFiles = native.Archives
                .Concat(native.Dylibs.SelectMany(d => d.ImportLibrary is null ? [d.File] : new[] { d.File, d.ImportLibrary }))
                .Concat(sharedRt is not null ? [sharedRt.RuntimeFile] : []);
            var lines = LinkLines(inputs, libraries, linkPaths, prebuiltFiles);
            if (!UpToDate(executable, record, inputs, lines))
            {
                using var step = BuildStatus.Begin("Linking", $"{project.BinaryName} ({Shown(executable)})");
                build.LinkExecutable(inputs, executable, libraries, linkPaths);
                File.WriteAllText(record, lines);
            }
            if (File.Exists(names)) File.Copy(names, NamesOf(executable), overwrite: true);
            PutBeside(beside, executable);
            used.Add(record);
            Keep();
            return (0, executable);
        }
        catch (CBuildException failure)
        {
            // a link whose failure the build can read is said as its findings; the rest as it is
            if (failure.LinkerOutput is { } linker && site is not null)
                LinkReport.Say(linker, failure.Message, request.Target, site,
                    () => Compile(project, TextWriter.Null, request.Profile, request.Target), error);
            else Say.Error(error, "LYR-BLD0001", failure.Message);
            return (2, null);
        }
    }

    /// <summary>The front end over <paramref name="request"/>'s program and its C, written into the
    /// cache with what stands beside the units (<paramref name="manifest"/>): the units' paths and
    /// the header's directory, <c>null</c> for a program the compiler refuses. A method of its own,
    /// so that nothing of the front end is reachable from <see cref="Build"/> once it has returned.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (List<string> Sources, string HdrDir)? EmitC(BuildRequest request, TextWriter error, string cacheDir, string manifest,
        Dictionary<string, string> shownMap)
    {
        var project = request.Project;
        var embeds = manifest + ".embeds";
        var hdrRecord = manifest + ".hdr";
        var shownRecord = manifest + ".shown";
        var said = manifest + ".said";
        var names = manifest + ".names";
        var header = manifest + ".h";
        string hdrDir;
        var result = request.Carried is { } carried
            ? carried.Compile(project, error, request.Profile, request.Target, request.ToolchainVersion)
            : CompileSaying(project, error, request.Profile, request.Target);
        if (result is null) return null;
        FrontEndMemory.Watch.Value?.Held(result);
        FrontEndMemory.Watch.Value?.Held(result.Ir!);
        FrontEndMemory.Watch.Value?.Held(result.Sources);
        var read = result.Embedded.Select(file => $"{FileKey(file)} {file}").ToList();
        var paths = new List<string>();
        using (var emitting = BuildStatus.Begin("Emitting", "the C"))
        {
            // each unit is written as it comes and let go: the C of a large program is several
            // times the program it was written from
            var modules = new List<(CEmitter.Piece Piece, string Path)>();
            var instances = new List<string>();
            var entryPath = "";
            hdrDir = "";
            foreach (var piece in CEmitter.Pieces(result.Ir!, result.Sources, StdlibRoot,
                request.Profile.OverflowChecks, request.Profile.Opt >= 1, partBudget: PartBudget))
            {
                if (piece.Kind == CEmitter.PieceKind.Header)
                {
                    hdrDir = Path.Combine(cacheDir, "hdr", Key(Placeless(project, piece.Text)));
                    BuildStatus.Emitted("the program header", WriteOnce(Path.Combine(hdrDir, "prog.h"), piece.Text));
                    continue;
                }
                var prefix = piece.Kind switch { CEmitter.PieceKind.Entry => "entry", CEmitter.PieceKind.Module => "mod", _ => "inst" };
                // the name says whose code it is: the unit list is all a build that is up to date reads
                if (piece.Std) prefix += "-std";
                var path = Path.Combine(cacheDir, "units", $"{prefix}-{Key(Placeless(project, piece.Text))}.c");
                var fresh = WriteOnce(path, piece.Text);
                BuildStatus.Emitted(piece.Kind switch
                {
                    CEmitter.PieceKind.Entry => "the entry unit",
                    CEmitter.PieceKind.Module => $"module {piece.Name}",
                    _ => $"a generic instance ({piece.Name})",
                }, fresh);
                if (piece.Kind == CEmitter.PieceKind.Entry) entryPath = path;
                else if (piece.Kind == CEmitter.PieceKind.Module) modules.Add((piece with { Text = "" }, path));
                else instances.Add(path);
            }

            paths.Add(entryPath);
            shownMap[entryPath] = project.BinaryName;
            foreach (var (module, path) in modules.OrderBy(m => m.Piece.Order, CEmitter.ModuleOrder))
            {
                paths.Add(path);
                shownMap[path] = $"{project.BinaryName} ({module.Name})";
            }
            foreach (var path in instances)
            {
                paths.Add(path);
                shownMap[path] = $"{project.BinaryName} (a generic instance)";
            }

            emitting.What = paths.Count == 1 ? "1 C unit" : $"{paths.Count} C units";
        }
        WriteOnce(names, string.Concat(CEmitter.DebugNames(result.Ir!, result.Sources).Select(line => line + "\n")));
        if (project.Library is not null && RuntimeArchive.SourceRoot() is { } api)
            WriteOnce(header, CEmitter.Header(result.Ir!, project.Name,
                File.ReadAllText(Path.Combine(RuntimeLayout.IncludeDir(api), "lyric.h"))));
        if (read.Count > 0) File.WriteAllLines(embeds, read);
        else File.Delete(embeds);
        WriteOnce(hdrRecord, hdrDir + "\n");
        WriteOnce(shownRecord, string.Concat(shownMap.Select(kv => $"{kv.Key}\t{kv.Value}\n")));
        // findings that cannot be read back — in a synthesized file — leave the units unlisted:
        // the next build runs the front end again and says them itself
        if (DiagnosticStore.Save(said, result.Sources, result.Diagnostics.Diagnostics))
            WriteOnce(manifest, string.Join("\n", paths) + "\n");
        return (paths, hdrDir);
    }

    /// <summary>What a library's units are compiled with, the runtime's among them: code that may be
    /// loaded at any address — a Windows image is such code anyway —, and in a shared library every
    /// symbol hidden but those <c>LYRIC_API</c> names, its exports and the runtime's start and stop.</summary>
    private static IReadOnlyList<string> LinkageOf(LibraryKind kind, Target target) => (kind, target.Os) switch
    {
        (LibraryKind.Static, TargetOs.Windows) => [],
        (LibraryKind.Static, _) => ["-fPIC"],
        (LibraryKind.Cdylib or LibraryKind.Shared, TargetOs.Windows) => ["-DLYRIC_BUILDING_SHARED"],
        _ => ["-fPIC", "-fvisibility=hidden", "-DLYRIC_BUILDING_SHARED"],
    };

    /// <summary>What the native parts of the program's packages bring for one target: the C units,
    /// the archives and shared libraries by their full paths, the libraries by name, each once where it
    /// first stands, and the files that go beside the binary — the shared libraries' and the build
    /// scripts'.</summary>
    private sealed record NativeLink(
        List<CUnit> Units, List<string> Archives, List<Dylib> Dylibs, List<string> Libraries, List<string> Beside)
    {
        /// <summary>What pkg-config gave the link: the directories it searches, and the flags that are no library.</summary>
        public List<string> SearchDirs { get; } = [];
        public List<string> Args { get; } = [];
        public List<string> Frameworks { get; } = [];

        /// <summary>The package each of <see cref="Units"/> is, in their order; the package each
        /// archive and shared library is, by its path.</summary>
        public List<string> UnitOwners { get; } = [];
        public Dictionary<string, string> FileOwners { get; } = [];

        /// <summary>Where each library by name and each framework was first named.</summary>
        public Dictionary<string, LinkOrigin> LibraryOrigins { get; } = [];
        public Dictionary<string, LinkOrigin> FrameworkOrigins { get; } = [];
    }

    /// <summary>A native part the build cannot link for its target — a framework or a library of
    /// pkg-config where the host is not the target's system —, or pkg-config that does not answer.</summary>
    internal sealed class NativeRefusal(string code, string message, int exit) : Exception(message)
    {
        public string Code { get; } = code;
        public int Exit { get; } = exit;
    }

    /// <summary>
    /// The native parts of the program's packages for the target (spec 15 §5), in link order: the
    /// packages before the packages they depend on, the root's first (<see cref="LinkOrder"/>). A
    /// package's sources see its <c>include</c>, <c>&lt;lyric.h&gt;</c>, and the <c>include</c> of each
    /// package it declares — not of those that one depends on — and get its <c>defines</c>. A path
    /// <c>@name/…</c> lies in the package's source tree <c>name</c>, read here, where the target
    /// needs it, and only here (spec 15 §5.3).
    /// <c>null</c> after reporting: a prebuilt file that is not there or not the package's, two
    /// files of one name beside the binary, a Mach-O library the binary would not find beside it.
    /// </summary>
    /// <exception cref="ManifestException">A source tree cannot be read, or is not what its hash or the lock says.</exception>
    private static NativeLink? Native(Project project, Target target, IReadOnlyList<string> paths, string runtimeInclude,
        ScriptDirectives directives, TextWriter error)
    {
        var link = new NativeLink([], [], [], [], []);
        if (project.Graph is { } graph)
        {
            string Tree(Manifest manifest, string name) => graph.Trees is { } trees
                ? trees.Directory(manifest, name)
                : throw new InvalidOperationException("a graph read without its lock has no source trees");
            string Full(Manifest manifest, string path) => NativePart.TreePath(path) is { } tree
                ? Path.Combine(Tree(manifest, tree.Name), tree.Within)
                : Path.Combine(manifest.Root, path);
            foreach (var manifest in LinkOrder(graph))
            {
                // the manifest's part, and what the package's script adds to it (spec 15 §8 rule 3)
                var part = manifest.NativeFor(target).With(directives.PartOf(manifest.Name));
                var system = SystemLibraries(manifest, part, target);
                List<string> include = [.. part.Include.Select(directory => Full(manifest, directory)), .. system.Include, runtimeInclude];
                foreach (var dependency in manifest.Dependencies.Select(d => d.Name).Distinct().Order(StringComparer.Ordinal))
                    if (graph.Packages.TryGetValue(dependency, out var declared))
                        include.AddRange(declared.NativeFor(target).Include.Select(directory => Full(declared, directory)));
                List<string> defines = [.. part.Defines, .. system.Defines];
                link.Units.AddRange(part.SourceFiles(manifest.Root, name => Tree(manifest, name))
                    .Select(file => new CUnit(file, defines, include, ExtraFlags: paths)));
                var written = manifest.NativeFor(target);
                // a script's C library: its own include first, its own definitions and flags alone
                foreach (var library in directives.LibrariesOf(manifest.Name))
                {
                    var sources = (NativePart.None with { Sources = library.Sources }).SourceFiles(manifest.Root, name => Tree(manifest, name));
                    List<string> own = [.. library.Include.Select(directory => Full(manifest, directory)), .. include];
                    link.Units.AddRange(sources.Select(file => new CUnit(file, [.. defines, .. library.Defines], own,
                        ExtraFlags: [.. paths, .. library.Flags])));
                }
                while (link.UnitOwners.Count < link.Units.Count) link.UnitOwners.Add(manifest.Name);
                LinkOrigin From(IReadOnlyList<string> manifestKey, string key, string name) =>
                    new(manifest, manifestKey.Contains(name) ? key : system.Libraries.Contains(name) || system.Frameworks.Contains(name) ? "pkgConfig" : "script");
                foreach (var library in part.Libs.Concat(system.Libraries)) link.LibraryOrigins.TryAdd(library, From(written.Libs, "libs", library));
                foreach (var framework in part.Frameworks.Concat(system.Frameworks))
                    link.FrameworkOrigins.TryAdd(framework, From(written.Frameworks, "frameworks", framework));
                foreach (var dir in system.SearchDirs)
                    if (!link.SearchDirs.Contains(dir)) link.SearchDirs.Add(dir);
                foreach (var arg in system.Args)
                    if (!link.Args.Contains(arg)) link.Args.Add(arg);
                foreach (var framework in part.Frameworks.Concat(system.Frameworks))
                    if (!link.Frameworks.Contains(framework)) link.Frameworks.Add(framework);
                foreach (var archive in part.Archives)
                {
                    if (Prebuilt(manifest, archive, Full(manifest, archive), "archives", error) is not { } full) return null;
                    if (!link.Archives.Contains(full)) link.Archives.Add(full);
                    link.FileOwners.TryAdd(full, manifest.Name);
                }
                foreach (var dylib in part.Dylibs)
                {
                    if (Prebuilt(manifest, dylib.File, Full(manifest, dylib.File), "dylibs", error) is not { } file) return null;
                    string? import = null;
                    if (dylib.ImportLibrary is { } lib && (import = Prebuilt(manifest, lib, Full(manifest, lib), "dylibs", error)) is null) return null;
                    if (target.Os == TargetOs.MacOs && MachO.InstallName(file) is { } name && !name.StartsWith("@rpath/", StringComparison.Ordinal))
                    {
                        Say.Error(error, "LYR-BLD0006",
                            $"{manifest.Name}'s '{dylib.File}' names itself '{name}', so a binary would not find it beside itself — "
                            + $"give it the install name '@rpath/{Path.GetFileName(file)}' (install_name_tool -id @rpath/{Path.GetFileName(file)} {dylib.File}, or link it with -Wl,-install_name,@rpath/{Path.GetFileName(file)})");
                        return null;
                    }
                    if (target.Os == TargetOs.Linux && Elf.HasSoname(file) == false)
                    {
                        Say.Error(error, "LYR-BLD0006",
                            $"{manifest.Name}'s '{dylib.File}' has no soname, so a binary would record the path it was linked from and "
                            + $"not find it beside itself — give it one (patchelf --set-soname {Path.GetFileName(file)} {dylib.File}, or link it with -Wl,-soname,{Path.GetFileName(file)})");
                        return null;
                    }
                    var full = new Dylib(file, import);
                    if (!link.Dylibs.Contains(full)) link.Dylibs.Add(full);
                    link.FileOwners.TryAdd(full.Linked, manifest.Name);
                }
                foreach (var library in part.Libs.Concat(system.Libraries))
                    if (!link.Libraries.Contains(library)) link.Libraries.Add(library);
            }
            // a tree lies in the user's cache: its sources are named by their package and tree, as
            // the packages' are by their names, wherever the cache is
            if (graph.Trees?.Read.ToList() is { Count: > 0 } read)
            {
                string[] maps = [.. read.Select(t => $"-ffile-prefix-map={Path.TrimEndingDirectorySeparator(t.Directory)}={t.Package}/@{t.Name}")];
                for (var i = 0; i < link.Units.Count; i++)
                    link.Units[i] = link.Units[i] with { ExtraFlags = [.. link.Units[i].ExtraFlags ?? [], .. maps] };
            }
        }
        // what lies beside the binary: the shared libraries, then what the scripts put there
        var beside = link.Dylibs.Select(d => (d.File, Whose: "[native] dylibs"))
            .Concat(directives.Beside.Select(file => (File: file, Whose: "build.besideBinary"))).ToList();
        foreach (var clash in beside.GroupBy(b => Path.GetFileName(b.File), BuildScripts.FileNames).Where(g => g.Count() > 1))
        {
            Say.Error(error, "LYR-BLD0006",
                $"two files named '{clash.Key}' would lie beside the binary: {string.Join(" and ", clash.Select(b => $"'{b.File}' ({b.Whose})"))}");
            return null;
        }
        link.Beside.AddRange(beside.Select(b => b.File).Distinct());
        return link;
    }

    /// <summary>
    /// What a native part takes from the machine (spec 15 §5 rules 9–11): its <c>pkgConfig</c> names
    /// asked of pkg-config on the host, and whether its frameworks can be had — both are the host's,
    /// so a build for another system that needs one is refused before it compiles (<c>LYR-BLD0004</c>,
    /// exit 2). Both need the target to be the host: zig finds the SDK's frameworks for the Mac it runs
    /// on, and with a target named — even this Mac's own — not at all (measured with zig 0.16).
    /// </summary>
    internal static PkgConfigAnswer SystemLibraries(Manifest manifest, NativePart part, Target target)
    {
        if (part.Frameworks.Count > 0 && target.Os == TargetOs.MacOs && !target.IsHost)
            throw new NativeRefusal("LYR-BLD0004",
                $"{manifest.Name} links the framework{(part.Frameworks.Count > 1 ? "s" : "")} {string.Join(", ", part.Frameworks)}, from the macOS SDK, "
                + (OperatingSystem.IsMacOS()
                    ? $"which the C compiler finds for this Mac's own target only — build for {target.Triple} on such a Mac"
                    : $"and this host is not macOS — build for {target.Triple} on a Mac"), 2);
        if (part.PkgConfig.Count == 0) return PkgConfigAnswer.None;
        if (!target.IsHost)
            throw new NativeRefusal("LYR-BLD0004",
                $"{manifest.Name} links {string.Join(", ", part.PkgConfig)} through pkg-config, which knows the libraries of this host, "
                + $"and the build is for {target.Triple} — build it on that system, or bring the library in 'archives'", 2);
        try { return PkgConfig.Query(part.PkgConfig); }
        catch (PkgConfigException failed)
        {
            throw new NativeRefusal("LYR-BLD0004", $"{manifest.Name}'s pkgConfig: {failed.Message}", 2);
        }
    }

    /// <summary>A prebuilt file a manifest names, by its full path; <c>null</c> after reporting where
    /// it is not there, or not part of the package's content — what the package is when it is
    /// read from git, and what the lock holds the bytes of (spec 15 §5 rule 7). A tree's file is no
    /// part of the content: it has only to be there.</summary>
    private static string? Prebuilt(Manifest manifest, string path, string place, string key, TextWriter error)
    {
        // a tree's file, and an archive a build script made (by its full path), is no part of the content
        if (NativePart.TreePath(path) is null && !Path.IsPathRooted(path) && !PackageContent.Holds(manifest, path))
        {
            Say.Error(error, "LYR-PKG0002",
                $"{manifest.Name}'s '{path}' in '{key}' is not part of the package's content: put it under native/, or name it in [package] include");
            return null;
        }
        var full = Path.GetFullPath(place);
        if (File.Exists(full)) return full;
        Say.Error(error, "LYR-PKG0002", $"{manifest.Name}'s manifest names '{path}' in '{key}', and there is no such file");
        return null;
    }

    /// <summary>The packages in link order: each before the packages it depends on, the root first —
    /// a single-pass linker then finds every symbol after the code that asks for it. Of two that do
    /// not depend on each other, the one with the lesser name first.</summary>
    internal static IReadOnlyList<Manifest> LinkOrder(PackageGraph graph)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var after = new List<Manifest>();
        void Visit(Manifest manifest)
        {
            if (!done.Add(manifest.Name)) return;
            // the greater names first: the order is reversed below
            foreach (var name in manifest.Dependencies.Select(d => d.Name).OrderDescending(StringComparer.Ordinal))
                if (graph.Packages.TryGetValue(name, out var dependency)) Visit(dependency);
            after.Add(manifest);
        }
        Visit(graph.Root);
        foreach (var manifest in graph.Packages.Values.OrderByDescending(m => m.Name, StringComparer.Ordinal)) Visit(manifest);
        after.Reverse();
        return after;
    }

    /// <summary>
    /// The same bytes from wherever the package lies (as Go's <c>-trimpath</c>): each path a
    /// binary would carry — a <c>#line</c>'s file, the C file's own, the runtime's headers — written
    /// as the package's name or <c>lyric</c> instead (<c>-ffile-prefix-map</c>). The project's root
    /// first, then each package outside it: a prefix inside another would be mapped twice.
    /// </summary>
    private static List<string> PathMaps(Project project, string runtimeRoot) =>
        [.. Places(project).Append((From: runtimeRoot, To: "lyric"))
            .Select(m => $"-ffile-prefix-map={Path.TrimEndingDirectorySeparator(m.From)}={m.To}")];

    /// <summary>The names a binary's debug information writes for the places its sources lie —
    /// each package's name, <c>lyric</c> for the runtime —, with the places: what a debugger maps
    /// back to find a source.</summary>
    public static IReadOnlyList<(string Name, string Place)> SourcePlaces(Project project) =>
        [.. Places(project).Select(p => (p.To, Path.TrimEndingDirectorySeparator(p.From))),
         .. RuntimeArchive.SourceRoot() is { } runtime ? new[] { ("lyric", Path.TrimEndingDirectorySeparator(runtime)) } : []];

    /// <summary>Where the program's packages lie, and the name each is written as: the project's
    /// root first, then each package outside it.</summary>
    internal static List<(string From, string To)> Places(Project project)
    {
        var places = new List<(string From, string To)> { (project.Root, project.Name) };
        if (project.Graph is { } graph)
            foreach (var (name, manifest) in graph.Packages.OrderBy(p => p.Key, StringComparer.Ordinal))
                if (!places.Any(m => Inside(manifest.Root, m.From))) places.Add((manifest.Root, name));
        return places;
    }

    /// <summary>A unit's text with the packages' places written as their names — as its #line
    /// directives spell them, backslashes doubled — for a name that does not depend on where the
    /// program lies.</summary>
    private static string Placeless(Project project, string text)
    {
        foreach (var (from, to) in Places(project))
        {
            var root = Path.TrimEndingDirectorySeparator(from);
            text = text.Replace(root.Replace("\\", "\\\\"), to, StringComparison.Ordinal).Replace(root, to, StringComparison.Ordinal);
        }
        return text;
    }

    private static bool Inside(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    /// <summary>The compiler, by the identity of its assemblies — the front end's and the
    /// emitter's. A deterministic build gives the same bytes the same id, so a compiler that
    /// changed keys new C even where no version string moved — a change to the lowering alone
    /// once reused the old C — and an unchanged one finds what it emitted before.</summary>
    /// <summary>The compiler's identity, for what else is keyed by it — a build script's state.</summary>
    internal static string CompilerKey => CompilerIdentity;

    /// <summary>The version a build script's key carries where no request names one (<c>--emit</c>).</summary>
    private const string ScriptVersion = "emit";

    /// <summary>Every package's <c>gen/</c> that is there, by name.</summary>
    internal static IReadOnlyDictionary<string, string>? GenRoots(Project project) =>
        project.Graph?.Packages.Where(p => !p.Value.IsScript && Directory.Exists(p.Value.GenRoot))
            .ToDictionary(p => p.Key, p => p.Value.GenRoot, StringComparer.Ordinal);

    private static readonly string CompilerIdentity = string.Join(",",
        typeof(SourceCompiler).Assembly.ManifestModule.ModuleVersionId,
        typeof(CEmitter).Assembly.ManifestModule.ModuleVersionId);

    /// <summary>What the C depends on besides the compiler: the entry module, every source file of
    /// the package — its manifest too — or the single file, and every file of the standard library,
    /// each by its path and its content. Keyed by the entry file alone, a change to an imported
    /// module — or to the standard library beside a toolchain whose version did not move — reused
    /// the old C.</summary>
    /// <summary>The program's file as <see cref="BuildRequest.ExecutableSuffix"/> names it.</summary>
    public static string SuffixedExecutable(Project project, BuildProfile profile, Target target, string suffix) =>
        Suffixed(project.Executable(profile, target), suffix);

    /// <summary>The files a program's build reads that a watching build looks at: every file under the packages' source roots and
    /// <c>gen/</c>, their manifests and <c>build.lyr</c>, and a single file.</summary>
    public static IEnumerable<string> WatchedFiles(Project project)
    {
        var files = new List<string>();
        void Tree(string root)
        {
            if (Directory.Exists(root)) files.AddRange(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        }
        if (project.Graph is { } graph)
            foreach (var (_, manifest) in graph.Packages)
            {
                files.Add(manifest.File);
                if (manifest.IsScript) continue;
                Tree(manifest.SourceRoot);
                Tree(manifest.GenRoot);
                var script = Path.Combine(Path.GetDirectoryName(manifest.File)!, "build.lyr");
                if (File.Exists(script)) files.Add(script);
            }
        if (project.Graph is null || project.Manifest is null) files.Add(project.Source);
        if (project.ModuleRoots is { } modules)
            foreach (var (_, root) in modules) Tree(root);
        return files;
    }

    /// <summary><paramref name="file"/> with <paramref name="suffix"/> between its name and its extension.</summary>
    private static string Suffixed(string file, string suffix) =>
        suffix.Length == 0 ? file
            : Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file) + suffix + Path.GetExtension(file));

    /// <summary>What the build reads of the program besides the text of its modules: the manifests, the names of the files
    /// under the roots, the standard library not (it does not change while a build is kept). What
    /// <see cref="CarriedProgram"/> goes on from the model of the last check as long as it holds; the text of a module that
    /// changed is what the model is given.</summary>
    internal static string ShapeKey(Project project) => SourcesKey(project, pathsOnly: true);

    private static string SourcesKey(Project project, bool pathsOnly = false)
    {
        var parts = new List<string> { project.Module };
        if (project.Graph is { } graph)
        {
            // Every package of the graph: a changed dependency builds anew as a changed module does.
            foreach (var (name, manifest) in graph.Packages.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                parts.Add(name);
                parts.Add(File.ReadAllText(manifest.File));
                if (!manifest.IsScript) AddTree(parts, manifest.SourceRoot, pathsOnly);
                if (!manifest.IsScript && Directory.Exists(manifest.GenRoot))
                {
                    parts.Add("gen/");
                    AddTree(parts, manifest.GenRoot, pathsOnly);
                }
            }
        }
        // A single file — a build script among them, with a graph of its own or none — is its own
        // entry, outside every package's src/, and its module spaces beside it.
        if (project.Graph is null || project.Manifest is null) parts.Add(pathsOnly ? project.Source : File.ReadAllText(project.Source));
        if (project.ModuleRoots is { } modules)
            foreach (var (name, root) in modules.OrderBy(m => m.Key, StringComparer.Ordinal))
            {
                parts.Add(name);
                if (Directory.Exists(root)) AddTree(parts, root, pathsOnly);
            }
        // The test program: what the toolchain wrote, and the package's tests/ it reads.
        if (project.EntryText is { } text) parts.Add(text);
        if (project.TestRoot is { } tests)
        {
            parts.Add("tests/");
            AddTree(parts, tests, pathsOnly);
        }
        if (!pathsOnly) AddTree(parts, StdlibRoot);
        return Key([.. parts]);
    }

    /// <summary>
    /// A library built by itself: every module under its <c>src/</c> through
    /// the build scripts, the front end and the lowering, one compilation — a check; there is no
    /// program to build. Exit 0 when it holds, 1 after reporting.
    /// </summary>
    public static int CheckLibrary(LibraryException library, TextWriter error, BuildProfile profile, Target target, string version,
        LintArgs lints)
    {
        var (exit, result) = CheckPackage(library.Manifest, library.Graph, error, profile, target, version, lints);
        if (result is null) return exit;
        return result.Render(error) ? 0 : 1;
    }

    /// <summary>
    /// <c>lyric check</c> (spec 14 §1.1): a program through everything its build does before the C —
    /// the build scripts, for what they write into <c>gen/</c>, the front end and its lints,
    /// <c>comptime</c>, the lowering and its gate —, its findings said as <c>build</c> says them; no
    /// C and no binary. Exit 0, or 1 after reporting.
    /// </summary>
    public static int CheckProgram(Project project, BuildProfile profile, Target target, string version, TextWriter error)
    {
        using var held = OutLock.Take(project.OutDir, error);
        if (CCompiler.Locate() is { } compiler)
        {
            var (ran, directives) = BuildScripts.Run(project, target, profile, compiler, version, error);
            if (directives is null) return ran;
        }
        BuildStatus.Say("Checking", Described(project));
        return CompileSaying(project, error, profile, target) is null ? 1 : 0;
    }

    /// <summary>The library of a package that has programs too — where <c>src/lib.lyr</c> is, every
    /// module under <c>src/</c>, in one compilation —: what no program imports is checked here.
    /// Exit 0, or 1 after reporting; 0 for a package without one. <paramref name="program"/> is
    /// one of the package's, checked before: its scripts have run.</summary>
    public static int CheckLibraryBeside(Project program, BuildProfile profile, Target target, TextWriter error)
    {
        var manifest = program.Manifest!;
        if (!HasLibrary(manifest)) return 0;
        using var held = OutLock.Take(program.OutDir, error);
        BuildStatus.Say("Checking", $"{manifest.Name} v{manifest.Version} (its library)");
        var result = LibraryBeside(program, profile, target);
        BuildStatus.Warned(result.Diagnostics.UnsaidWarnings(Lyric.Core.Rendering.RenderStyle.Current));
        return result.Render(error) ? 0 : 1;
    }

    private static bool HasLibrary(Manifest manifest) =>
        File.Exists(Path.Combine(manifest.SourceRoot, $"{Lyric.Resolver.Compilation.RootModuleFile}.lyr"));

    private static CompileResult LibraryBeside(Project program, BuildProfile? profile, Target? target) =>
        SourceCompiler.CheckProject(SourcesOf(program.Manifest!), OptionsFor(program, profile, target) with { Library = true });

    /// <summary>What <c>lyric check</c> of a package with programs reads, one compilation each,
    /// nothing rendered: what <c>lyric fix</c> reads. Each program with what it imports and, where
    /// <c>src/lib.lyr</c> is, every module under <c>src/</c> —
    /// <see cref="CheckLibraryBeside"/>'s. <paramref name="programs"/> is all of the package's.</summary>
    public static IReadOnlyList<Func<CompileResult>> ChecksOf(IReadOnlyList<Project> programs)
    {
        List<Func<CompileResult>> checks = [.. programs.Select(program => (Func<CompileResult>)(() => Check(program)))];
        if (HasLibrary(programs[0].Manifest!)) checks.Add(() => LibraryBeside(programs[0], null, null));
        return checks;
    }

    /// <summary>
    /// <c>lyric check</c> of several programs of one package, or of one beside the package's
    /// library, as one compilation: each module once, however many programs import it. Exit 0 where
    /// it found nothing to refuse, 1 where the check found an error that is theirs
    /// (<see cref="CompileResult.Standing"/>) — the findings said —, or a build script's where one
    /// failed; <c>null</c> where the programs are to be checked one by one: one compilation would not
    /// say what they say (<see cref="CompileResult.Apart"/>), or it refused what came after the
    /// check.
    /// </summary>
    public static int? CheckTogether(IReadOnlyList<Project> programs, BuildProfile profile, Target target, string version,
        TextWriter error)
    {
        if (!MayBeOne(programs)) return null;
        var first = programs[0];
        var manifest = first.Manifest!;
        var library = HasLibrary(manifest);

        using var held = OutLock.Take(first.OutDir, error);
        if (CCompiler.Locate() is { } compiler)
            foreach (var program in programs)
            {
                var (ran, directives) = BuildScripts.Run(program, target, profile, compiler, version, error);
                if (directives is null) return ran;
            }
        BuildStatus.Say("Checking", $"{manifest.Name} v{manifest.Version} ({programs.Count} program{(programs.Count == 1 ? "" : "s")}"
            + $"{(library ? " and its library" : "")})");
        CompileResult result;
        using (var phases = new StatusProgress())
            result = InOne(programs, OptionsFor(first, profile, target) with { Progress = phases });
        ReportProfile(result);
        if (result.Apart is { } why)
        {
            BuildStatus.SayVerbose("Checking", $"program by program: {why}");
            return null;
        }
        if (result.Standing)
        {
            BuildStatus.Warned(result.Diagnostics.UnsaidWarnings(Lyric.Core.Rendering.RenderStyle.Current));
            result.Render(error);
            return 1;
        }
        if (result.Diagnostics.HasErrors || result.Ir is null || !SubsetGate.Check(result.Ir, result.Diagnostics)) return null;
        BuildStatus.Warned(result.Diagnostics.UnsaidWarnings(Lyric.Core.Rendering.RenderStyle.Current));
        result.Render(error);
        return 0;
    }

    /// <summary>Whether the programs can be one compilation at all: more than one thing to read,
    /// and each its own entry.</summary>
    private static bool MayBeOne(IReadOnlyList<Project> programs) =>
        (programs.Count > 1 || HasLibrary(programs[0].Manifest!))
        && programs.Select(p => p.Module).Distinct(StringComparer.Ordinal).Count() == programs.Count;

    /// <summary>The programs of a package, and its library, as one compilation: what <c>check</c>
    /// and <c>fix</c> read. Whether it stands for them, the result says.</summary>
    private static CompileResult InOne(IReadOnlyList<Project> programs, CompilerOptions options)
    {
        var manifest = programs[0].Manifest!;
        var library = HasLibrary(manifest);
        // the library's modules hold the programs' entries; without it, the entries are the roots
        var roots = library ? SourcesOf(manifest) : programs.Select(SourceOf).ToList();
        return SourceCompiler.CheckProject(roots, options with
        {
            ProgramEntries = programs.Select(p => p.Module).ToList(), LibraryRoots = library,
        });
    }

    /// <summary>What a pass of <c>lyric fix</c> reads of all the programs at once, or <c>null</c>
    /// where it reads each by itself (<see cref="ChecksOf"/>): where one compilation would not say
    /// what they say, and where a finding offers to write an import — which module it names comes
    /// from what is loaded, and together is more than each loads.</summary>
    public static CompileResult? ReadTogether(IReadOnlyList<Project> programs)
    {
        if (!MayBeOne(programs)) return null;
        var result = InOne(programs, OptionsFor(programs[0], null, null) with { Lower = false });
        if (result.Apart is not null || (result.Diagnostics.HasErrors && !result.Standing)) return null;
        return result.Diagnostics.Diagnostics.SelectMany(d => d.Notes ?? []).Any(note => note.Fix is
                { Applicability: Lyric.Core.Applicability.Safe } fix && fix.Span.Start == fix.Span.End
                && fix.Text.TrimStart().StartsWith("import ", StringComparison.Ordinal))
            ? null
            : result;
    }

    /// <summary>The front end on a program's source, nothing rendered: what <c>lyric fix</c> reads.</summary>
    public static CompileResult Check(Project project) =>
        SourceCompiler.Check(SourceOf(project), OptionsFor(project, null, null));

    /// <summary>The options a program's source is checked under, without a profile: what the
    /// editor checks a single file with.</summary>
    public static CompilerOptions CheckOptions(Project project) => OptionsFor(project, null, null);

    /// <summary>The front end on a library's modules, nothing rendered: what <c>lyric fix</c> reads.
    /// No build script runs, as none does for a program <c>fix</c> reads.</summary>
    public static CompileResult Check(LibraryException library, LintArgs? lints) =>
        ModulesOf(PackageItself(library.Manifest, library.Graph, lints), null, null);

    /// <summary>
    /// A package's modules checked as a whole, where no program is compiled — <c>check</c> and
    /// <c>build</c> of a library, <c>doc</c>, <c>api</c> —: its packages' build scripts first, as
    /// before a program, for what they write into <c>gen/</c>, then every module under <c>src/</c>
    /// in one compilation, nothing rendered. No result, and the exit code, where a script stopped it.
    /// </summary>
    public static (int Exit, CompileResult? Result) CheckPackage(Manifest manifest, PackageGraph graph, TextWriter error,
        BuildProfile? profile = null, Target? target = null, string version = ScriptVersion, LintArgs? lints = null)
    {
        var package = PackageItself(manifest, graph, lints);
        using var held = OutLock.Take(package.OutDir, error);
        if (CCompiler.Locate() is { } compiler)
        {
            var (ran, directives) = BuildScripts.Run(package, target ?? Target.Host,
                profile ?? BuildProfile.Of(Lyric5.Toolchain.Profile.Debug), compiler, version, error);
            if (directives is null) return (ran, null);
        }
        return (0, ModulesOf(package, profile, target));
    }

    /// <summary>The build scripts of the project's packages, as <c>check</c> runs them before it
    /// reads a program: for what they write into <c>gen/</c>. The exit code where one stopped it,
    /// else null. <c>fix</c> runs them once, before its first pass.</summary>
    public static int? RunBuildScripts(Project project, BuildProfile profile, string version, TextWriter error)
    {
        if (CCompiler.Locate() is not { } compiler) return null;
        using var held = OutLock.Take(project.OutDir, error);
        var (ran, directives) = BuildScripts.Run(project, Target.Host, profile, compiler, version, error);
        return directives is null ? ran : null;
    }

    /// <summary>The project that stands for a package as a whole: no program's entry, its modules
    /// all of them.</summary>
    public static Project PackageItself(Manifest manifest, PackageGraph graph, LintArgs? lints) =>
        new(Path.Combine(manifest.SourceRoot, $"{Lyric.Resolver.Compilation.RootModuleFile}.lyr"), manifest.Name, manifest.Name,
            manifest.Root, manifest)
        {
            Graph = graph,
            LintArgs = lints ?? LintArgs.None,
        };

    private static CompileResult ModulesOf(Project package, BuildProfile? profile, Target? target) =>
        SourceCompiler.CheckProject(SourcesOf(package.Manifest!), OptionsFor(package, profile, target));

    /// <summary>Every module under a package's <c>src/</c>.</summary>
    private static List<ScriptSource> SourcesOf(Manifest manifest) => Directory.Exists(manifest.SourceRoot)
        ? Directory.EnumerateFiles(manifest.SourceRoot, "*.lyr", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => ScriptSource.FromDisk(file, Project.ModulePathOf(manifest, file)!))
            .ToList()
        : [];

    internal static void AddTree(List<string> parts, string root, bool pathsOnly = false)
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*.lyr", SearchOption.AllDirectories)
                     .Select(file => (Relative: Path.GetRelativePath(root, file).Replace('\\', '/'), Full: file))
                     .OrderBy(file => file.Relative, StringComparer.Ordinal))
        {
            parts.Add(file.Relative);
            if (!pathsOnly) parts.Add(File.ReadAllText(file.Full));
        }
    }

    /// <summary>A content-named file is written once: a second writer of the same path writes
    /// the same bytes, and the first to move wins. True when this call wrote it.</summary>
    private static bool WriteOnce(string path, string text)
    {
        if (File.Exists(path)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(partial, text);
        try { File.Move(partial, path, overwrite: false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(path)) { File.Delete(partial); return false; }
        return true;
    }

    /// <summary>A file's content as a key: what an embedded file was when the program read it.</summary>
    internal static string FileKey(string file) => System.Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    /// <summary>Whether every file the cached program embedded is still what it read — none
    /// embedded holds trivially.</summary>
    private static bool EmbedsHold(string embeds)
    {
        if (!File.Exists(embeds)) return true;
        foreach (var line in File.ReadAllLines(embeds))
        {
            var at = line.IndexOf(' ');
            if (at < 0) return false;
            var file = line[(at + 1)..];
            if (!File.Exists(file) || FileKey(file) != line[..at]) return false;
        }
        return true;
    }

    /// <summary>A binary is that link when it was linked from these very inputs — the record in the
    /// cache names them — and is newer than each. Newer alone is not enough: the inputs are
    /// content-keyed and cached, so a build that goes back to inputs built earlier — the other
    /// collector's archive, a profile field and back — finds every one older than the
    /// binary the other inputs made.</summary>
    private static bool UpToDate(string executable, string record, IReadOnlyList<string> inputs, string lines)
    {
        if (!File.Exists(executable)) return false;
        if (!File.Exists(record) || File.ReadAllText(record) != lines) return false;
        var linked = File.GetLastWriteTimeUtc(executable);
        return inputs.All(input => File.GetLastWriteTimeUtc(input) <= linked);
    }

    /// <summary>The link a binary was made by, a line each: its inputs, where it searched, the
    /// libraries by name — and the SHA-256 of each file in <paramref name="held"/>, the prebuilt
    /// ones a package brings, which nothing names by their content otherwise (spec 15 §5 rule 12).</summary>
    private static string LinkLines(IEnumerable<string> inputs, IEnumerable<string> libraries, LinkPaths paths,
        IEnumerable<string>? held = null) =>
        string.Join("\n", inputs
            .Concat(paths.SearchDirs.Select(dir => "-L" + dir))
            .Concat(libraries.Select(library => "-l" + library))
            .Concat(paths.Args ?? [])
            .Concat((paths.Frameworks ?? []).Select(framework => "-framework " + framework))
            .Concat(paths.OwnDirFirst ? ["own-dir-first"] : [])
            .Concat((held ?? []).Select(file => $"sha256 {System.Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))} {file}"))) + "\n";

    /// <summary>The files the build scripts put beside the binary, copied into its directory under
    /// their own names — each only where what lies there is not already the same bytes, so an
    /// up-to-date build touches nothing.</summary>
    private static void PutBeside(IReadOnlyList<string> files, string executable)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        foreach (var file in files)
        {
            var target = Path.Combine(dir, Path.GetFileName(file));
            if (File.Exists(target) && new FileInfo(target).Length == new FileInfo(file).Length
                && File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
                continue;
            File.Copy(file, target, overwrite: true);
        }
    }

    internal static string Key(params string[] parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(part));
            sha.AppendData([0]);
        }
        return System.Convert.ToHexStringLower(sha.GetHashAndReset())[..16];
    }
}
