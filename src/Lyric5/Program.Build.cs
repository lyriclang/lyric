using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5;

public static partial class Program
{
    // --- build, run, check and expand ----------------------------------------------------------

    /// <summary>What a verb over programs does with them.</summary>
    private enum BuildVerb { Build, Run, Check, Expand }

    /// <summary>The profile's fields a flag sets for one build, <c>--x</c> on and <c>--no-x</c> off:
    /// the field flag over the profile (spec 15 §4).</summary>
    private static readonly (string Flag, Func<BuildProfile, bool, BuildProfile> Set)[] FieldFlags =
    [
        ("lto", (p, on) => p with { Lto = on }),
        ("debug-info", (p, on) => p with { DebugInfo = on }),
        ("deny-warnings", (p, on) => p with { DenyWarnings = on }),
        ("overflow-checks", (p, on) => p with { OverflowChecks = on }),
        ("fast-math", (p, on) => p with { FastMath = on }),
    ];

    /// <summary>
    /// <c>build</c>, <c>run</c>, <c>check</c>, and <c>expand</c>, which chooses a program as
    /// <c>run</c> does and prints its entry module after the macros' expansion instead of building
    /// it. <c>check</c> takes the programs through everything a build does before the C — the build
    /// scripts, the front end, the lints, <c>comptime</c> — and makes neither C nor a binary.
    /// </summary>
    private static int Build(string[] args, LintArgs lints, BuildVerb how)
    {
        var verb = how.ToString().ToLowerInvariant();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool run = how == BuildVerb.Run, expand = how == BuildVerb.Expand, check = how == BuildVerb.Check;
        if (Verbs.Read(Verbs.Find(verb)!, args, Unknown, out var refused) is not { } parsed) return refused;
        if (parsed.Rest is not null && !run) return Unknown("'--' separates the program's arguments, which only 'run' passes on");
        if (parsed.Words.Count > 1) return Unknown($"'{verb}' takes one file, got '{parsed.Words[0]}' and '{parsed.Words[1]}'");
        var values = parsed.Values;
        var flags = parsed.Flags;
        var file = parsed.Words.Count == 1 ? parsed.Words[0] : null;
        var programArgs = parsed.Rest ?? [];

        // The package here or above, or the file named — a module of its package, or a package of
        // its own. '-C <dir>': where the search for the package starts, and what a relative file is
        // relative to — the process's own directory stays as it is.
        var baseDirectory = Path.GetFullPath(values.GetValueOrDefault("-C", Directory.GetCurrentDirectory()));
        if (!Directory.Exists(baseDirectory))
        {
            Say.Error(Console.Error, "LYR-CLI0001", $"no such directory '{baseDirectory}'");
            return 2;
        }
        if (file is not null) file = Path.GetFullPath(file, baseDirectory);
        // '--offline': what is read from git comes from the user's cache, nothing is fetched.
        var offline = flags.Contains("--offline");
        // '--locked': the lock as it is — what it does not hold, or holds besides, refused.
        var locked = flags.Contains("--locked");

        if (flags.Contains("--shared") && !flags.Contains("--lib"))
            return Unknown("'--shared' says which library '--lib' builds; without '--lib' there is none");
        if (flags.Contains("--lib")) return BuildLibrary(values, flags, baseDirectory, file, lints, offline, locked, clock);

        // The programs this command is about: a package's every one, or the file's.
        List<Project> programs;
        LibraryException? library = null;
        try
        {
            if (file is null)
            {
                if (Project.ProgramsOf(baseDirectory, offline, locked) is not { } package)
                {
                    Say.Error(Console.Error, "LYR-CLI0004", "no lyric.toml here or above", $"lyric {verb} <file.lyr> builds one file alone");
                    return 2;
                }
                programs = [.. package];
            }
            else
            {
                if (values.ContainsKey("--bin")) return Unknown("'--bin' names a program of the package; a file is a program by itself");
                if (!File.Exists(file))
                {
                    Say.Error(Console.Error, "LYR-CLI0001", $"no such file '{file}'");
                    return 2;
                }
                programs = [Project.ForFile(file, offline, locked)];
            }
        }
        catch (ManifestException manifestRefused)
        {
            Say.Manifest(Console.Error, manifestRefused);
            return manifestRefused.Exit;
        }
        catch (LibraryException libraryRefused)
        {
            // 'build' and 'check' check a library — under its profile, below —; there is nothing to
            // run, and nothing to print.
            if (run || expand || values.ContainsKey("--emit"))
            {
                Say.Error(Console.Error, "LYR-CLI0005", $"{libraryRefused.Message}");
                return 2;
            }
            library = libraryRefused;
            programs = [];
        }

        // The toolchain the packages ask for: one below it refuses them.
        try { ToolchainCheck.Check(library?.Graph ?? programs[0].Graph, DisplayVersion()); }
        catch (ManifestException manifestRefused)
        {
            Say.Manifest(Console.Error, manifestRefused);
            return manifestRefused.Exit;
        }

        // Which program: '--bin' names one; 'run' and '--emit' take the package's src/main.lyr — or
        // its only program —; 'build' and 'check' take every one.
        if (library is null && file is null)
        {
            if (values.TryGetValue("--bin", out var bin))
            {
                var named = programs.FirstOrDefault(p => p.BinaryName == bin);
                if (named is null)
                    return Unknown($"no program '{bin}' in package '{programs[0].Name}': {string.Join(", ", programs.Select(p => p.BinaryName))}");
                programs = [named];
            }
            else if (run || expand || values.ContainsKey("--emit"))
            {
                var main = programs.FirstOrDefault(p => p.Binary is null) ?? (programs.Count == 1 ? programs[0] : null);
                if (main is null)
                {
                    Say.Error(Console.Error, "LYR-CLI0007",
                        $"package '{programs[0].Name}' has several programs and no src/main.lyr: "
                        + string.Join(", ", programs.Select(p => p.BinaryName)),
                        $"--bin <name> names the one to {(run ? "run" : expand ? "expand" : "print")}");
                    return 2;
                }
                programs = [main];
            }
        }

        if (ProfileOf(values, flags, library?.Manifest ?? programs[0].Manifest) is not { } profile) return 2;
        if (!Profiles.SayRetired(profile, library?.Manifest ?? programs[0].Manifest, lints, values.ContainsKey("--gc"), Console.Error)) return 1;

        Target target;
        try { target = values.TryGetValue("--target", out var triple) ? Target.Parse(triple) : Target.Host; }
        catch (ArgumentException)
        {
            return Unknown($"unknown target '{values["--target"]}': {string.Join(", ", Target.Tier1.Select(t => t.Triple))}");
        }
        // 'check' and '--emit' refuse it too: they say what a build of this command line would
        if (TargetCpus.Refusal(profile.TargetCpu, target) is { } cannot) return Unknown(cannot);

        if (library is not null)
        {
            BuildStatus.Toolchain(DisplayVersion(), target);
            BuildStatus.Say("Checking", $"{library.Manifest.Name} v{library.Manifest.Version}");
            var libExit = Pipeline.CheckLibrary(library, Console.Error, profile, target, DisplayVersion(), lints);
            if (libExit == 0) Finished(profile, clock, []);
            return libExit;
        }
        programs = [.. programs.Select(p => p with { LintArgs = lints })];

        // the emission is the target's too: 'comptime if (target.os == …)' chose for it
        if (values.TryGetValue("--emit", out var emit))
        {
            if (emit is not ("ir" or "c")) return Unknown($"unknown emission '{emit}': ir, c");
            return Pipeline.Emit(programs[0], emit, Console.Out, Console.Error, profile, target);
        }
        if (expand) return Pipeline.Expand(programs[0], Console.Out, Console.Error, profile, target);
        if (check)
        {
            BuildStatus.Toolchain(DisplayVersion(), target, null, BuildStatus.ProfileSummary(profile));
            // the whole package, not one program of it ('--bin', a file): in one compilation
            // where that says the same
            var whole = file is null && !values.ContainsKey("--bin");
            var exit = 0;
            if (whole && Pipeline.CheckTogether(programs, profile, target, DisplayVersion(), Console.Error) is { } together)
                exit = together;
            else
                // one command, one count of what is over the limit
                Lyric.Core.DiagnosticEngine.WithOneCount(Console.Error, () =>
                {
                    // every program said, the first that fails deciding the exit
                    foreach (var program in programs)
                        exit = Math.Max(exit, Pipeline.CheckProgram(program, profile, target, DisplayVersion(), Console.Error));
                    // the whole package: its library too
                    if (whole) exit = Math.Max(exit, Pipeline.CheckLibraryBeside(programs[0], profile, target, Console.Error));
                });
            if (exit == 0) Finished(profile, clock, []);
            return exit;
        }

        if (CompilerFor(profile, target, values.GetValueOrDefault("--cc")) is not { } compiler) return 2;
        BuildStatus.Toolchain(DisplayVersion(), target, NoteOf(compiler, values.GetValueOrDefault("--cc")), BuildStatus.ProfileSummary(profile));

        if (flags.Contains("--watch"))
        {
            if (values.ContainsKey("--emit") || flags.Contains("--lib"))
                return Unknown("'--watch' builds programs again; '--emit' and '--lib' make something else");
            if (run && !target.IsHost) return Unknown($"'--watch' runs the program here, and '{target.Triple}' is not this machine");
            return Watching(programs, profile, target, compiler, run, programArgs, baseDirectory, clock);
        }

        string? executable = null;
        var produced = new List<string>();
        foreach (var program in programs)
        {
            var (exit, built) = Pipeline.Build(new BuildRequest(program, profile, target, compiler, DisplayVersion()), Console.Error);
            if (exit != 0 || built is null) return exit;
            executable = built;
            produced.Add(built);
            Lyric.Core.Rendering.RenderStyle.Current.Events?.Artifact("binary", program.BinaryName, built);
        }
        Finished(profile, clock, produced);
        if (!run) return 0;
        if (!target.IsHost)
        {
            Say.Error(Console.Error, "LYR-CLI0003", $"'{target.Triple}' is not this machine; the binary is at {executable}");
            return 2;
        }
        // the build's count before the program, whose output follows on the same stream
        Lyric.Core.Rendering.RenderStyle.Current.Events?.Summary();
        BuildStatus.Say("Running", Pipeline.Shown(executable!));
        // in the directory the command stands in: -C's, as if the toolchain had been started there
        // the program may run for hours: the driver does not hold on to what compiled it
        FrontEndMemory.Release();
        return programs[0].Window && target.Os == TargetOs.Windows
            ? ProcessRunner.RunWindow(executable!, programArgs, baseDirectory)
            : ProcessRunner.RunInherited(executable!, programArgs, baseDirectory);
    }

    /// <summary>The last status lines of a build that succeeded: the profile, what it compiles with,
    /// and how long the command took; what it made, with its size; what else there is to say of it.</summary>
    private static void Finished(BuildProfile profile, System.Diagnostics.Stopwatch clock, IReadOnlyList<string> produced)
    {
        BuildStatus.Finished(profile, clock.Elapsed);
        foreach (var file in produced)
            BuildStatus.Say("Produced", $"{Pipeline.Shown(file)} ({BuildStatus.Size(new FileInfo(file).Length)})");
        BuildStatus.Summary();
    }

    /// <summary>
    /// <c>build --lib</c>: the package's <c>src/lib.lyr</c> and what it imports as a library C links
    /// — <c>lib&lt;name&gt;.a</c>, or with <c>--shared</c> the system's shared library — and its
    /// header <c>&lt;name&gt;.h</c>, under <c>out/&lt;profile&gt;/&lt;target&gt;/</c>.
    /// </summary>
    private static int BuildLibrary(Dictionary<string, string> values, HashSet<string> flags, string baseDirectory, string? file,
        LintArgs lints, bool offline, bool locked, System.Diagnostics.Stopwatch clock)
    {
        if (file is not null) return Unknown("'--lib' builds the package's library, src/lib.lyr; a file is a program by itself");
        if (values.ContainsKey("--bin")) return Unknown("'--bin' names a program of the package; '--lib' builds its library");
        if (values.ContainsKey("--emit")) return Unknown("'--emit' prints a program's IR or C; '--lib' builds the library");
        Project? project;
        try { project = Project.LibraryOf(baseDirectory, flags.Contains("--shared") ? LibraryKind.Shared : LibraryKind.Static, offline, locked); }
        catch (ManifestException manifestRefused)
        {
            Say.Manifest(Console.Error, manifestRefused);
            return manifestRefused.Exit;
        }
        if (project is null)
        {
            Say.Error(Console.Error, "LYR-CLI0004", "no lyric.toml here or above", "'--lib' builds a package's src/lib.lyr");
            return 2;
        }
        if (!File.Exists(project.Source))
        {
            Say.Error(Console.Error, "LYR-CLI0001", $"no such file '{project.Source}'", "a library C links starts from the package's src/lib.lyr");
            return 2;
        }
        try { ToolchainCheck.Check(project.Graph!, DisplayVersion()); }
        catch (ManifestException manifestRefused)
        {
            Say.Manifest(Console.Error, manifestRefused);
            return manifestRefused.Exit;
        }
        if (ProfileOf(values, flags, project.Manifest) is not { } profile) return 2;
        if (!Profiles.SayRetired(profile, project.Manifest, lints, values.ContainsKey("--gc"), Console.Error)) return 1;
        Target target;
        try { target = values.TryGetValue("--target", out var triple) ? Target.Parse(triple) : Target.Host; }
        catch (ArgumentException)
        {
            return Unknown($"unknown target '{values["--target"]}': {string.Join(", ", Target.Tier1.Select(t => t.Triple))}");
        }
        if (CompilerFor(profile, target, values.GetValueOrDefault("--cc")) is not { } compiler) return 2;
        BuildStatus.Toolchain(DisplayVersion(), target, NoteOf(compiler, values.GetValueOrDefault("--cc")), BuildStatus.ProfileSummary(profile));
        IReadOnlyList<LibraryKind> kinds = flags.Contains("--shared")
            ? [profile.Runtime == RuntimeLinkage.Shared ? LibraryKind.Shared : LibraryKind.Cdylib]
            : project.Manifest?.LibraryKinds is { Count: > 0 } manifestKinds
                ? manifestKinds
                : [LibraryKind.Static];
        var produced = new List<string>();
        List<string> staticLinkArgs = [];
        foreach (var kind in kinds)
        {
            var reqProfile = kind == LibraryKind.Shared
                ? profile with { Runtime = RuntimeLinkage.Shared }
                : kind == LibraryKind.Cdylib && !values.ContainsKey("--runtime")
                    ? profile with { Runtime = RuntimeLinkage.Static }
                    : profile;
            var (exit, built, linkArgs) = Pipeline.BuildLibrary(
                new BuildRequest(project with { Library = kind, LintArgs = lints }, reqProfile, target, compiler, DisplayVersion()),
                Console.Error);
            if (exit != 0 || built is null) return exit;
            produced.Add(built);
            var shared = kind is LibraryKind.Shared or LibraryKind.Cdylib;
            if (!shared) staticLinkArgs.AddRange(linkArgs);
            if (Lyric.Core.Rendering.RenderStyle.Current.Events is { } events)
                events.Artifact("library", project.Name, built, shared ? null : linkArgs);
            else if (!shared && linkArgs.Count > 0)
                Console.Error.WriteLine($"note: link {built} with {string.Join(' ', linkArgs)}");
        }
        Finished(profile, clock, produced);
        return 0;
    }

    /// <summary>The profile: '--profile', else LYRIC_PROFILE, else debug — built in, or
    /// the root manifest's; a field flag changes a field for this build alone. <c>null</c> after
    /// reporting a command line that asks for none.</summary>
    private static BuildProfile? ProfileOf(Dictionary<string, string> values, HashSet<string> flags, Manifest? manifest)
    {
        if (values.TryGetValue("-j", out var jobs))
        {
            if (!int.TryParse(jobs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) || count < 1)
            {
                Unknown($"'-j' takes the number of C units to compile at once, 1 or more, not '{jobs}'");
                return null;
            }
            CBuild.Jobs = count;
        }
        if (flags.Contains("--no-cache")) CBuild.Fresh = true;
        var profileName = values.GetValueOrDefault("--profile")
                          ?? (Environment.GetEnvironmentVariable("LYRIC_PROFILE") is { Length: > 0 } fromEnvironment ? fromEnvironment : "debug");
        BuildProfile profile;
        try { profile = Profiles.Resolve(manifest, profileName); }
        catch (ArgumentException unknown)
        {
            Unknown(unknown.Message);
            return null;
        }
        if (values.TryGetValue("--opt", out var opt))
        {
            if (opt is not ("0" or "1" or "2" or "3" or "size"))
            {
                Unknown($"'--opt' is a level from 0 to 3 or size, not '{opt}'");
                return null;
            }
            profile = profile with { Opt = opt == "size" ? 2 : opt[0] - '0', OptSize = opt == "size" };
        }
        if (values.TryGetValue("--gc", out var gcName))
        {
            if (Collectors.Parse(gcName) is not { } gc)
            {
                Unknown($"'--gc' is immix or boehm, not '{gcName}'");
                return null;
            }
            profile = profile with { Gc = gc };
        }
        if (values.TryGetValue("--runtime", out var runtimeName))
        {
            var rt = runtimeName switch
            {
                "static" => RuntimeLinkage.Static,
                "shared" => RuntimeLinkage.Shared,
                _ => (RuntimeLinkage?)null,
            };
            if (rt is null)
            {
                Unknown($"'--runtime' is static or shared, not '{runtimeName}'");
                return null;
            }
            profile = profile with { Runtime = rt.Value };
        }
        if (values.TryGetValue("--target-cpu", out var cpu))
        {
            if (!TargetCpus.All.Contains(cpu))
            {
                Unknown($"'--target-cpu' is {TargetCpus.Listed}, not '{cpu}'");
                return null;
            }
            profile = profile with { TargetCpu = cpu };
        }
        foreach (var (field, set) in FieldFlags)
        {
            bool on = flags.Contains("--" + field), off = flags.Contains("--no-" + field);
            if (on && off)
            {
                Unknown($"'--{field}' and '--no-{field}' ask for opposite things");
                return null;
            }
            if (on || off) profile = set(profile, on);
        }
        return profile;
    }

    /// <summary>The compiler for the header, with where the choice of it came from.</summary>
    private static BuildStatus.CompilerNote NoteOf(CCompiler compiler, string? ccOverride)
    {
        var origin = !string.IsNullOrWhiteSpace(ccOverride) ? "--cc"
            : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LYRIC_CC")) ? "LYRIC_CC"
            : compiler.Path.StartsWith(Path.Combine(LyricHome.Root, "zig") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? "installed zig"
            : "PATH";
        return new BuildStatus.CompilerNote(compiler.Name, compiler.Version, compiler.Path, origin);
    }

    /// <summary>A compiler that is there and could not be started: the system's reason, in place of
    /// "not found".</summary>
    private static void SayUnstarted(ProcessStartException why) => Say.Error(Console.Error, "LYR-BLD0001",
        $"{why.Message}\nif the machine is short of memory, compile fewer C units at once with '-j'");

    /// <summary>The C compiler a profile and target build with; <c>null</c> after reporting that
    /// there is none.</summary>
    private static CCompiler? CompilerFor(BuildProfile profile, Target? target = null, string? ccOverride = null)
    {
        if (TargetCpus.Refusal(profile.TargetCpu, target ?? Target.Host) is { } cannot)
        {
            Unknown(cannot);
            return null;
        }
        var requested = string.IsNullOrWhiteSpace(ccOverride) ? null : ccOverride;
        if (requested is not null)
        {
            var chosen = CCompiler.Locate(requested, LyricHome.Root, out var why);
            if (chosen is null)
            {
                if (why is not null) { SayUnstarted(why); return null; }
                Console.Error.WriteLine($"error[LYR-CLI0002]: C compiler '{requested}' was not found — put zig, clang or gcc on the PATH, or pass another path");
                return null;
            }
            if (profile.RequiresClang && chosen.Kind != CCompilerKind.Clang)
            {
                Console.Error.WriteLine($"error[LYR-CLI0002]: the {profile.Name} profile needs clang; {chosen.Name} ships no sanitizer runtime for it");
                return null;
            }
            return chosen;
        }
        if (profile.RequiresClang)
        {
            var clang = CCompiler.Locate(CCompilerKind.Clang, out var why);
            if (clang is null && why is not null) SayUnstarted(why);
            else if (clang is null)
                Console.Error.WriteLine($"error[LYR-CLI0002]: the {profile.Name} profile needs clang, and none was found");
            return clang;
        }
        var compiler = CCompiler.Locate(out var unstarted);
        // When cross-compiling without an explicit LYRIC_CC override, fall back to zig if the
        // default compiler found on host cannot cross-compile (e.g. clang or gcc).
        if (compiler is not null && target is { IsHost: false } && !compiler.CanCrossCompile
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LYRIC_CC"))
            && CCompiler.Locate(CCompilerKind.Zig) is { } zig)
            compiler = zig;
        if (compiler is null && unstarted is not null) SayUnstarted(unstarted);
        else if (compiler is null)
            Console.Error.WriteLine("error[LYR-CLI0002]: no C compiler found — 'lyric toolchain install zig' installs the one this toolchain is tested with; or put zig, clang or gcc on the PATH, or set LYRIC_CC");
        return compiler;
    }
}
