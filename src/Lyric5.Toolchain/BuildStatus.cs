using System.Diagnostics;
using System.Globalization;

namespace Lyric5.Toolchain;

/// <summary>
/// The build's status lines on the standard error (spec 14 §1.1): each step that does work says one
/// line as it starts — a word right-aligned in twelve columns, then what it works on —, and what is
/// up to date says nothing. A timed step (<see cref="Begin"/>) ends with its time on its own line
/// where the standard error is a terminal, its count of the C units drawn over it meanwhile; a log
/// reads a whole line as the step starts, and the times together at the end. The driver's, for one
/// command: set before the build and cleared after it; <c>-q</c> and <c>--json</c> leave it unset.
/// </summary>
public static class BuildStatus
{
    /// <summary>
    /// What belongs to one command's build: the status lines' settings and counters, the times, and
    /// the C build's own (<c>-v</c> echo, <c>-j</c>, <c>--no-cache</c>). It follows the command's
    /// flow of execution (an <see cref="AsyncLocal{T}"/>, so the workers it starts see it) and not the
    /// process: two builds in one process — the tests run several — no longer write into each other's
    /// lines or lists, and one's <c>--no-cache</c> or <c>-v</c> does not reach the other.
    /// </summary>
    public sealed class Session
    {
        internal readonly object Gate = new();
        internal readonly List<(string Word, TimeSpan Time)> Times = [];
        internal Step? Open;
        internal bool Drawn;
        internal int Warnings, Units, Cached;
        // the C the build wrote: the units it made and those whose text the cache had not yet seen
        internal int Emitted;
        internal readonly List<string> NewUnits = [];
        internal long Clock = Stopwatch.GetTimestamp();
        internal TimeSpan Cpu = Environment.CpuUsage.TotalTime;
        internal readonly List<(string Phase, TimeSpan Time)> ProfilePhases = [];
        internal readonly Dictionary<string, (TimeSpan Parse, TimeSpan Check)> ProfileModules = new(StringComparer.Ordinal);
        internal int ModulesChecked;
        internal TextWriter? Writer;
        internal bool Color, Live, Verbose, Timings;
        internal string? ToolchainReason;

        /// <summary>See <see cref="CBuild.Echo"/>.</summary>
        public TextWriter? Echo { get; set; }

        /// <summary>See <see cref="CBuild.Jobs"/>.</summary>
        public int? Jobs { get; set; }

        /// <summary>See <see cref="CBuild.Fresh"/>.</summary>
        public bool Fresh { get; set; }
    }

    private static readonly AsyncLocal<Session?> Flow = new();

    /// <summary>What no command has opened: nothing is said, nothing set on it is kept. A reader
    /// outside any command (a test compiling C units on its own thread) gets this.</summary>
    private static readonly Session Detached = new();

    /// <summary>The session of the command this flow of execution runs, <see cref="Detached"/> where none.</summary>
    public static Session Current => Flow.Value ?? Detached;

    /// <summary>Starts the session of a command, in the flow that will run it; <see cref="Reset"/> ends
    /// it. Called by the driver first, so everything it starts sees the same session.</summary>
    public static Session OpenSession() => Flow.Value = new Session();

    /// <summary>The session a setter writes to: the command's, or — outside one — a session of its own
    /// for this flow, so a setter never changes <see cref="Detached"/>.</summary>
    internal static Session OwnSession => Own;

    private static Session Own => Flow.Value ?? OpenSession();

    /// <summary>Where the lines go; <c>null</c>: nowhere.</summary>
    public static TextWriter? Writer { get => Current.Writer; set => Own.Writer = value; }

    /// <summary>Whether the word is drawn in colour, as the diagnostics are.</summary>
    public static bool Color { get => Current.Color; set => Own.Color = value; }

    /// <summary>Whether a line is drawn over: a terminal, and no <c>-v</c> whose commands would land
    /// in the middle of it.</summary>
    public static bool Live { get => Current.Live; set => Own.Live = value; }

    /// <summary><c>-v</c>: each package and each C unit gets a line of its own.</summary>
    public static bool Verbose { get => Current.Verbose; set => Own.Verbose = value; }

    /// <summary><c>--timings</c>: the command ends with the time of each phase and of each module
    /// (<see cref="WriteTimings"/>), whether or not the status lines are said.</summary>
    public static bool Timings
    {
        get => Current.Timings;
        set
        {
            Own.Timings = value;
            Own.Clock = Stopwatch.GetTimestamp();
            Own.Cpu = Environment.CpuUsage.TotalTime;
        }
    }

    private static object Gate => Current.Gate;
    private static List<(string Word, TimeSpan Time)> Times => Current.Times;
    private static Step? _open { get => Current.Open; set => Own.Open = value; }
    private static bool _drawn { get => Current.Drawn; set => Own.Drawn = value; }
    private static int _warnings { get => Current.Warnings; set => Own.Warnings = value; }
    private static int _units { get => Current.Units; set => Own.Units = value; }
    private static int _cached { get => Current.Cached; set => Own.Cached = value; }
    private static List<(string Phase, TimeSpan Time)> ProfilePhases => Current.ProfilePhases;
    private static Dictionary<string, (TimeSpan Parse, TimeSpan Check)> ProfileModules => Current.ProfileModules;
    private static int _modulesChecked { get => Current.ModulesChecked; set => Own.ModulesChecked = value; }

    /// <summary>One step: <c>   Compiling app v0.1.0 (src/main.lyr)</c>.</summary>
    public static void Say(string word, string what)
    {
        if (Writer is not { } writer) return;
        lock (Gate)
        {
            CloseOpen(writer);
            EraseCount(writer);
            writer.WriteLine($"{Word(word)} {what}");
        }
    }

    /// <summary>A line <c>-v</c> alone says.</summary>
    public static void SayVerbose(string word, string what)
    {
        if (Verbose) Say(word, what);
    }

    /// <summary>Why this toolchain runs the command, where a setting chose it over the default
    /// (<c>lyric.toml</c>, <c>--toolchain</c>, <c>LYRIC_TOOLCHAIN</c>, the pin file); set by the
    /// driver from what the toolchain that handed the command on said.</summary>
    public static string? ToolchainReason { get => Current.ToolchainReason; set => Own.ToolchainReason = value; }

    /// <summary>The toolchain, the target and — where a build uses one — the C compiler: one line
    /// of them, and under <c>-v</c> a line each (Toolchain, Compiler with its path and where it came
    /// from, Target as host or cross, Profile).</summary>
    public static void Toolchain(string version, Target target, CompilerNote? compiler = null, string? profile = null)
    {
        var why = ToolchainReason is { Length: > 0 } reason ? $", chosen by {reason}" : "";
        if (!Verbose)
        {
            var cc = compiler is null ? "" : $", {compiler.Name} {compiler.Version} ({compiler.Origin})";
            Say("Toolchain", $"{version} ({target.Triple}){cc}{why}");
            return;
        }
        Say("Toolchain", version + why);
        if (compiler is not null) Say("Compiler", $"{compiler.Name} {compiler.Version} ({compiler.Path}), from {compiler.Origin}");
        Say("Target", $"{target.Triple} ({(target.IsHost ? "host" : "cross")})");
        if (profile is not null) Say("Profile", profile);
    }

    /// <summary>The C compiler as the header says it: its name, version and path, and where the
    /// choice of it came from — <c>--cc</c>, <c>LYRIC_CC</c>, the installed zig, the PATH.</summary>
    public sealed record CompilerNote(string Name, string Version, string Path, string Origin);

    /// <summary>A profile's key settings as the <c>Finished</c> line summarizes them.</summary>
    public static string ProfileSummary(BuildProfile profile)
    {
        var details = new List<string> { $"opt {profile.OptName}" };
        if (profile.DebugInfo) details.Add("debug info");
        details.Add(profile.OverflowChecks ? "checked" : "wrapping");
        if (profile.Lto) details.Add("lto");
        if (profile.FastMath) details.Add("fast math");
        if (profile.TargetCpu != TargetCpus.Baseline) details.Add($"cpu {profile.TargetCpu}");
        if (profile.Gc == Collector.Boehm) details.Add("boehm gc");
        if (profile.Runtime == RuntimeLinkage.Shared) details.Add("shared runtime");
        if (profile.DenyWarnings) details.Add("deny warnings");
        return $"{profile.Name} [{string.Join(", ", details)}]";
    }

    /// <summary>The <c>Finished</c> status line with the profile summary and elapsed time.</summary>
    public static void Finished(BuildProfile profile, TimeSpan elapsed) =>
        Say("Finished", $"{ProfileSummary(profile)} in {Seconds(elapsed)}");

    /// <summary>A step that ends with its time, when the result is disposed. Nothing else is written
    /// to the standard error between the two but other status lines.</summary>
    public static Step Begin(string word, string what)
    {
        var step = new Step(word, what);
        if (Writer is not { } writer) return step;
        lock (Gate)
        {
            CloseOpen(writer);
            EraseCount(writer);
            if (Live)
            {
                writer.Write($"{Word(word)} {what}");
                writer.Flush();
                _open = step;
            }
            else writer.WriteLine($"{Word(word)} {what}");
        }
        return step;
    }

    /// <summary>The count of the units compiled so far, drawn over the last one: over the step
    /// that compiles them.</summary>
    public static void Count(int done, int total, string unit)
    {
        if (!Live || Writer is not { } writer) return;
        lock (Gate)
        {
            writer.Write($"\r{Word(_open?.Word ?? "Building")} [{done}/{total}] {unit}\u001b[K");
            writer.Flush();
            _drawn = _open is null;
        }
    }

    /// <summary>The count erased, where one is drawn outside a step: before a line of another kind,
    /// and when the units are done.</summary>
    public static void Done()
    {
        if (Writer is not { } writer) return;
        lock (Gate) EraseCount(writer);
    }

    /// <summary>What the front end found, for the last line.</summary>
    public static void Warned(int warnings)
    {
        lock (Gate) _warnings += warnings;
    }

    /// <summary>The C units of a program and how many came from the cache, for the last line.</summary>
    public static void Units(int units, int cached)
    {
        lock (Gate)
        {
            _units += units;
            _cached += cached;
        }
    }

    /// <summary>One unit of the C a build wrote: <paramref name="isNew"/> when its text was not in the
    /// cache yet, so it has to be compiled; <paramref name="what"/> says whose it is, for
    /// <c>--timings</c>.</summary>
    public static void Emitted(string what, bool isNew)
    {
        lock (Gate)
        {
            Current.Emitted++;
            if (isNew) Current.NewUnits.Add(what);
        }
    }

    /// <summary>What a finished build leaves to read after <c>Finished</c>: the warnings and the
    /// cache, where there is something to say of them, and in a log, whose lines carry no time, the
    /// steps' times.</summary>
    public static void Summary()
    {
        var parts = new List<string>();
        int warnings, cached, units;
        lock (Gate) (warnings, cached, units) = (_warnings, _cached, _units);
        if (warnings > 0) parts.Add(warnings == 1 ? "1 warning" : $"{warnings} warnings");
        if (cached > 0) parts.Add($"{cached} of {units} C units from the cache");
        if (parts.Count > 0) Say("Summary", string.Join("; ", parts));
        if (Live) return;
        // a worker may still end a step: the list is read as it stands under the lock, not enumerated while it grows
        List<(string Word, TimeSpan Time)> taken;
        lock (Gate) taken = [.. Times];
        if (taken.Count == 0) return;
        var times = taken.GroupBy(t => t.Word, StringComparer.Ordinal)
            .Select(g => $"{g.Key.ToLowerInvariant()} {Seconds(g.Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Time))}");
        Say("Timings", string.Join(", ", times));
    }

    /// <summary>What a run of the front end took, for <c>--timings</c>: its phases and modules, added
    /// to those of the command's other runs (the build scripts are compiled too).</summary>
    public static void Profile(IEnumerable<(string Phase, TimeSpan Time)> phases,
        IEnumerable<(string Module, TimeSpan Parse, TimeSpan Check)> modules, int modulesChecked)
    {
        if (!Timings) return;
        lock (Gate)
        {
            foreach (var (phase, time) in phases)
            {
                var at = ProfilePhases.FindIndex(p => p.Phase == phase);
                if (at < 0) ProfilePhases.Add((phase, time));
                else ProfilePhases[at] = (phase, ProfilePhases[at].Time + time);
            }
            foreach (var (module, parse, check) in modules)
            {
                ProfileModules.TryGetValue(module, out var had);
                ProfileModules[module] = (had.Parse + parse, had.Check + check);
            }
            _modulesChecked += modulesChecked;
        }
    }

    /// <summary>How many modules <see cref="WriteTimings"/> lists, the slowest first.</summary>
    public const int SlowestModules = 20;

    /// <summary>The <c>--timings</c> report (spec 14 §1.1): each phase of the command once —
    /// <c>read</c>, <c>parse</c>, <c>load</c>, <c>resolve</c>, <c>macros</c>, <c>check</c>,
    /// <c>comptime</c>, <c>lower</c>, <c>verify</c>, then the C steps <c>emit</c>, <c>cc</c>,
    /// <c>link</c> — with its time, the number of modules checked, and the slowest modules with their
    /// parse and check times. A phase that did not run is not listed. The times are the clock's; <c>cpu</c>
    /// after the <c>total</c> is the processor time of the process.</summary>
    public static void WriteTimings(TextWriter writer)
    {
        if (!Timings) return;
        var report = Report();
        writer.WriteLine("Timings:");
        foreach (var (phase, time) in report.Phases)
            writer.WriteLine($"  {phase,-10} {Seconds(time)}");
        // what no phase names — the runtime's archive, the native parts, the lock, the start —
        // and the whole, so the phases can be read against it
        var total = Stopwatch.GetElapsedTime(Current.Clock);
        var named = report.Phases.Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Time);
        writer.WriteLine($"  {"other",-10} {Seconds(total > named ? total - named : TimeSpan.Zero)}");
        writer.WriteLine($"  {"total",-10} {Seconds(total)}");
        // the times above are the clock's, which a busy machine stretches; this one is the work of this process on all its
        // threads, without the C compiler's and a script's, which are processes of their own
        writer.WriteLine($"  {"cpu",-10} {Seconds(Environment.CpuUsage.TotalTime - Current.Cpu)}");
        writer.WriteLine($"  modules checked: {report.ModulesChecked}");
        int emitted, madeNew, units, cached;
        List<string> fresh;
        lock (Gate) (emitted, fresh, units, cached) = (Current.Emitted, [.. Current.NewUnits], _units, _cached);
        madeNew = fresh.Count;
        if (emitted > 0 || units > 0)
        {
            writer.WriteLine($"  units: {emitted} of C, {madeNew} with text not seen before; {units - cached} of {units} objects compiled, {cached} from the cache");
            foreach (var what in fresh.Take(SlowestModules)) writer.WriteLine($"    new: {what}");
            if (fresh.Count > SlowestModules) writer.WriteLine($"    new: … and {fresh.Count - SlowestModules} more");
        }
        if (report.Modules.Count == 0) return;
        writer.WriteLine($"  slowest modules (parse, check){(report.Modules.Count > SlowestModules ? $", {SlowestModules} of {report.Modules.Count}" : "")}:");
        foreach (var (module, parse, check) in report.Modules.Take(SlowestModules))
            writer.WriteLine($"    {module,-40} {Seconds(parse)} {Seconds(check)}");
    }

    /// <summary>What <see cref="WriteTimings"/> says, as data: the phases in the order of the pipeline,
    /// the modules by their parse and check time, the slowest first.</summary>
    public static (IReadOnlyList<(string Phase, TimeSpan Time)> Phases,
        IReadOnlyList<(string Module, TimeSpan Parse, TimeSpan Check)> Modules, int ModulesChecked) Report()
    {
        lock (Gate)
        {
            var phases = new List<(string Phase, TimeSpan Time)>(ProfilePhases);
            // the C steps are the build's own: the emitting, the C compiler's units, the linker
            foreach (var (word, phase) in new[] { ("Emitting", "emit"), ("Compiling", "cc"), ("Linking", "link") })
            {
                var time = Times.Where(t => t.Word == word).Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Time);
                if (Times.Any(t => t.Word == word)) phases.Add((phase, time));
            }
            var modules = ProfileModules
                .Select(m => (m.Key, m.Value.Parse, m.Value.Check))
                .OrderByDescending(m => m.Parse + m.Check).ThenBy(m => m.Key, StringComparer.Ordinal)
                .ToList();
            return (phases, modules, _modulesChecked);
        }
    }

    /// <summary>A file's size as a reader takes it: <c>1.2 MB</c>.</summary>
    public static string Size(long bytes) =>
        bytes < 1024 ? $"{bytes} B"
        : bytes < 1024 * 1024 ? ((double)bytes / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " KB"
        : ((double)bytes / (1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    /// <summary>A time as the lines say it: <c>0.42s</c>.</summary>
    public static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + "s";

    /// <summary>Cleared after a command.</summary>
    public static void Reset()
    {
        if (Writer is { } writer)
            lock (Gate)
            {
                CloseOpen(writer);
                EraseCount(writer);
            }
        lock (Gate)
        {
            Times.Clear();
            ProfilePhases.Clear();
            ProfileModules.Clear();
            _modulesChecked = 0;
            Current.Emitted = 0;
            Current.NewUnits.Clear();
            _warnings = _units = _cached = 0;
        }
        Flow.Value = null;
    }

    /// <summary>A step begun by <see cref="Begin"/>; disposing it ends the step.</summary>
    public sealed class Step : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly Session _owner = Current;
        private bool _ended;

        internal Step(string word, string what)
        {
            Word = word;
            What = what;
        }

        internal string Word { get; }

        /// <summary>What it works on: known better at its end, the modules once they are loaded.</summary>
        public string What { get; set; }

        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            var time = Stopwatch.GetElapsedTime(_started);
            lock (_owner.Gate) _owner.Times.Add((Word, time));
            if (_owner.Writer is not { } writer) return;
            lock (_owner.Gate)
            {
                if (!ReferenceEquals(_owner.Open, this)) return;
                _owner.Open = null;
                writer.WriteLine($"\r{BuildStatus.Word(Word)} {What} {Seconds(time)}\u001b[K");
            }
        }
    }

    /// <summary>A step still open when another line comes: its line ends without a time.</summary>
    private static void CloseOpen(TextWriter writer)
    {
        if (_open is not { } open) return;
        _open = null;
        writer.WriteLine($"\r{Word(open.Word)} {open.What}\u001b[K");
    }

    private static void EraseCount(TextWriter writer)
    {
        if (!_drawn) return;
        writer.Write("\r\u001b[K");
        _drawn = false;
    }

    private static string Word(string word) => Color ? $"\u001b[1;32m{word,12}\u001b[0m" : $"{word,12}";
}
