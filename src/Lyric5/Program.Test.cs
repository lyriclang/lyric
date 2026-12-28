using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5;

public static partial class Program
{
    // --- test and bench ------------------------------------------------------------------------

    /// <summary>
    /// <c>lyric test</c>: the package's tests — every function it marks <c>@Test</c>, under
    /// <c>src/</c> and under <c>tests/</c> — built into one program for this machine and run, one
    /// after another, each in a task of its own; the program's exit is the command's: 0 when every
    /// test held, 1 when one failed or the program was refused. <c>--no-run</c> builds the program
    /// and prints its path instead: what a debugger launches.
    /// </summary>
    private static int Test(string[] args, LintArgs lints) =>
        Package(args, "test", "tests", null, lints, (project, profile, target, compiler, parsed, clock) =>
        {
            int? timeout = null;
            if (parsed.Values.TryGetValue("--timeout", out var given))
            {
                if (!int.TryParse(given, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                    return Unknown($"'--timeout' takes a number of seconds, 0 for no limit, not '{given}'");
                timeout = seconds;
            }
            return TestRun.Run(project, profile, target, compiler, DisplayVersion(), parsed.Every("-f"), Console.Out, Console.Error,
                run: !parsed.Flags.Contains("--no-run"), clock: clock, timeout: timeout);
        });

    /// <summary>
    /// <c>lyric bench</c>: the package's benchmarks — every function it marks <c>@Bench</c>, under
    /// <c>src/</c> and under <c>tests/</c> — built into one program for this machine, in the
    /// release profile unless <c>--profile</c> names another, and run one after another.
    /// <c>--save</c> names a file the run writes its times to, <c>--compare</c> one it reads to say
    /// how they changed. The program's exit is the command's.
    /// </summary>
    private static int Bench(string[] args, LintArgs lints) =>
        Package(args, "bench", "benchmarks", "release", lints, (project, profile, target, compiler, parsed, clock) =>
            BenchRun.Run(project, profile, target, compiler, DisplayVersion(), parsed.Every("-f"),
                parsed.Values.TryGetValue("--save", out var save) ? Path.GetFullPath(save) : "",
                parsed.Values.TryGetValue("--compare", out var compare) ? Path.GetFullPath(compare) : "",
                Console.Out, Console.Error, clock));

    /// <summary>A verb over the package of the nearest <c>lyric.toml</c> — <c>test</c>, <c>bench</c>:
    /// its options read, the package and its graph loaded, the profile chosen — <paramref name="profileDefault"/>
    /// where the command line names none, else as <c>build</c> chooses —, the target — this machine
    /// unless <c>--target</c> names another, as <c>build</c> and <c>run</c> take it —, and the
    /// compiler found; then <paramref name="run"/>.</summary>
    private static int Package(string[] args, string verb, string what, string? profileDefault,
        LintArgs lints, Func<Project, BuildProfile, Target, CCompiler, Parsed, System.Diagnostics.Stopwatch, int> run)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (Verbs.Read(Verbs.Find(verb)!, args, Unknown, out var unread) is not { } parsed) return unread;
        if (parsed.Words.Count > 0) return Unknown($"'{verb}' runs a package's {what} and takes no file, got '{parsed.Words[0]}'");
        if (parsed.Rest is not null) return Unknown($"unknown option '--' for '{verb}'");
        var values = parsed.Values;
        var flags = parsed.Flags;
        var baseDirectory = Path.GetFullPath(values.GetValueOrDefault("-C", Directory.GetCurrentDirectory()));
        if (!Directory.Exists(baseDirectory))
        {
            Say.Error(Console.Error, "LYR-CLI0001", $"no such directory '{baseDirectory}'");
            return 2;
        }

        Project project;
        try
        {
            if (Project.TestsOf(baseDirectory, flags.Contains("--offline"), flags.Contains("--locked")) is not { } found)
            {
                Say.Error(Console.Error, "LYR-CLI0004", "no lyric.toml here or above", $"lyric {verb} runs a package's {what}");
                return 2;
            }
            project = found with { LintArgs = lints };
            ToolchainCheck.Check(project.Graph, DisplayVersion());
        }
        catch (ManifestException refused)
        {
            Say.Manifest(Console.Error, refused);
            return refused.Exit;
        }

        if (profileDefault is not null) values.TryAdd("--profile", profileDefault);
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
        return run(project, profile, target, compiler, parsed, clock);
    }
}
