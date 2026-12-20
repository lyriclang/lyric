using System.Diagnostics;
using Lyric.Core;

namespace Lyric.Compiler;

/// <summary>What one front-end run took, by phase and by module (spec 14 §1.1, <c>--timings</c>).
/// Read from the phase reports the front end already makes (<see cref="ICompilerProgress"/>), not
/// from a second set of clocks: <see cref="PhaseTimings"/> sits between the front end and whatever
/// listens, and keeps what passes.</summary>
/// <param name="Phases">Each phase that ran, once, in the order it first ran: <c>read</c>, <c>parse</c>,
/// <c>load</c> (the imported modules' files read and parsed), <c>resolve</c>, <c>macros</c>, <c>check</c>,
/// <c>comptime</c>, <c>lower</c>, <c>verify</c>. A phase that ran in several pieces — the check of
/// the macros' expansion and of the program — is the sum of its pieces.</param>
/// <param name="Modules">What each module took to parse and to check. A module's parse is its file
/// read and parsed, wherever that happened (the entry's, or the loader's for an import); its check is
/// its declarations and the initializers of its globals. What the checker does for the program as a
/// whole — the <c>extend</c> blocks, the method sets, the flow analysis — belongs to no module, so
/// the modules' times add up to less than the phase.</param>
/// <param name="ModulesChecked">How many modules the checker walked: today every module of the
/// program except those a cache supplied.</param>
public sealed record CompileProfile(
    IReadOnlyList<(string Phase, TimeSpan Time)> Phases,
    IReadOnlyList<ModuleTime> Modules,
    int ModulesChecked)
{
    /// <summary>The time of a phase; zero where it did not run.</summary>
    public TimeSpan TimeOf(string phase) =>
        Phases.Where(p => p.Phase == phase).Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Time);
}

/// <summary>One module's parse and check times.</summary>
public sealed record ModuleTime(string Module, TimeSpan Parse, TimeSpan Check);

/// <summary>
/// Records the phase reports that pass through it and hands them on to <see cref="Inner"/>, if there
/// is one. The front end gets one of these in place of the listener it was given, so a run is timed
/// whether or not anyone is listening.
/// </summary>
internal sealed class PhaseTimings(ICompilerProgress? inner) : ICompilerProgress
{
    private readonly object _gate = new();
    private readonly List<string> _order = [];
    private readonly Dictionary<string, TimeSpan> _phases = new(StringComparer.Ordinal);
    private readonly List<string> _moduleOrder = [];
    private readonly Dictionary<string, (TimeSpan Parse, TimeSpan Check)> _modules = new(StringComparer.Ordinal);
    private readonly HashSet<string> _checked = new(StringComparer.Ordinal);
    private (string Name, long Started)? _open;

    public void BeginPhase(Phase phase, string detail = "")
    {
        lock (_gate) _open = (NameOf(phase, detail), Stopwatch.GetTimestamp());
        inner?.BeginPhase(phase, detail);
    }

    public void UpdateDetail(string detail) => inner?.UpdateDetail(detail);

    public void EndPhase(TimeSpan? elapsedOverride = null)
    {
        lock (_gate)
        {
            if (_open is { } open)
                Add(open.Name, elapsedOverride ?? Stopwatch.GetElapsedTime(open.Started));
            _open = null;
        }
        inner?.EndPhase(elapsedOverride);
    }

    public void ReportPhase(Phase phase, string detail, TimeSpan elapsed)
    {
        lock (_gate) Add(NameOf(phase, detail), elapsed);
        inner?.ReportPhase(phase, detail, elapsed);
    }

    public void ModuleDone(Phase phase, string module, TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (!_modules.TryGetValue(module, out var had)) _moduleOrder.Add(module);
            if (phase == Phase.Check) _checked.Add(module);
            _modules[module] = phase == Phase.Parse ? (had.Parse + elapsed, had.Check) : (had.Parse, had.Check + elapsed);
        }
        inner?.ModuleDone(phase, module, elapsed);
    }

    /// <summary>What was recorded so far.</summary>
    public CompileProfile Snapshot()
    {
        lock (_gate)
        {
            return new CompileProfile(
                _order.Select(name => (name, _phases[name])).ToList(),
                _moduleOrder.Select(m => new ModuleTime(m, _modules[m].Parse, _modules[m].Check)).ToList(),
                _checked.Count);
        }
    }

    private void Add(string name, TimeSpan time)
    {
        if (_phases.TryGetValue(name, out var had)) _phases[name] = had + time;
        else
        {
            _order.Add(name);
            _phases[name] = time;
        }
    }

    private static string NameOf(Phase phase, string detail) => phase switch
    {
        Phase.Read => "read",
        Phase.Parse => "parse",
        Phase.Load => "load",
        Phase.Resolve => "resolve",
        Phase.Check when detail == SourceCompiler.MacrosDetail => "macros",
        Phase.Check when detail == SourceCompiler.SitesDetail => "comptime",
        Phase.Check => "check",
        Phase.Lower => "lower",
        Phase.Verify => "verify",
        _ => phase.ToString().ToLowerInvariant(),
    };
}
