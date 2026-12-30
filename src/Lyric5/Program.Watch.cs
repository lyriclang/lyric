using System.Diagnostics;
using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5;

public static partial class Program
{
    // --- build --watch, run --watch ----------------------------------------------------------------

    /// <summary>How often the files are looked at while nothing builds, and how long they have to hold still before a build starts.</summary>
    private static readonly TimeSpan WatchPoll = TimeSpan.FromMilliseconds(300), WatchSettle = TimeSpan.FromMilliseconds(150);

    /// <summary>The two names a program that is kept running is linked under, one after the other: the file of the program that
    /// runs is not written over, which a system will not have.</summary>
    private static readonly string[] WatchSlots = [".a", ".b"];

    /// <summary>
    /// <c>build --watch</c> and <c>run --watch</c>: build, wait for a change in the sources, build again. The front end stays in this
    /// process (<see cref="CarriedProgram"/>) and goes on from its last check where an edit allows it. A build that fails says what it
    /// found, and the program that runs goes on; a build that goes through ends it and starts the new one. A program that ends by
    /// itself is waited for no longer: the next change starts it again. Ctrl+C ends the program, with what it started, and the watch
    /// after the build that runs; a second Ctrl+C ends it at once.
    /// </summary>
    private static int Watching(List<Project> programs, BuildProfile profile, Target target, CCompiler compiler, bool run,
        string[] programArgs, string baseDirectory, Stopwatch clock)
    {
        var carried = programs.Select(_ => new CarriedProgram()).ToList();
        var gate = new object();
        Process? running = null;
        var slot = 0;
        var stopping = 0;
        void Stop()
        {
            lock (gate)
            {
                if (running is null) return;
                try { if (!running.HasExited) { running.Kill(entireProcessTree: true); running.WaitForExit(5000); } }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                running.Dispose();
                running = null;
            }
        }
        bool StillRunning()
        {
            lock (gate)
            {
                try { return running is { HasExited: false }; }
                catch (InvalidOperationException) { return false; }
            }
        }
        ConsoleCancelEventHandler interrupted = (_, e) =>
        {
            e.Cancel = true;
            if (Interlocked.Increment(ref stopping) > 1) Environment.Exit(130);
            Stop();
        };
        Console.CancelKeyPress += interrupted;
        try
        {
            while (Volatile.Read(ref stopping) == 0)
            {
                clock.Restart();
                // each cycle counts for itself: the phases and the units of the one before are said
                BuildStatus.Reset();
                // what is looked at before the build: an edit that comes during it starts the next one
                var seen = WatchedState(programs);
                var produced = new List<string>();
                string? executable = null;
                var ok = true;
                for (var i = 0; i < programs.Count && ok; i++)
                {
                    // the running program holds its file: the new one is linked under the other name
                    var suffix = run ? WatchSlots[slot] : "";
                    var request = new BuildRequest(programs[i], profile, target, compiler, DisplayVersion())
                        { Carried = carried[i], ExecutableSuffix = suffix };
                    var (exit, built) = Pipeline.Build(request, Console.Error);
                    if (exit != 0 || built is null) { ok = false; break; }
                    executable = built;
                    produced.Add(built);
                }
                if (Volatile.Read(ref stopping) != 0) break;
                if (!ok)
                    BuildStatus.Say("Waiting", run && StillRunning() ? "for a change; the program that runs goes on" : "for a change");
                else
                {
                    Finished(profile, clock, produced);
                    if (run)
                    {
                        Stop();
                        BuildStatus.Say("Running", Pipeline.Shown(executable!));
                        FrontEndMemory.Release();
                        lock (gate)
                        {
                            running = ProcessRunner.StartInherited(executable!, programArgs, baseDirectory);
                            var started = running;
                            started.EnableRaisingEvents = true;
                            started.Exited += (_, _) =>
                            {
                                try { BuildStatus.Say("Ended", $"{Path.GetFileName(executable!)} with {started.ExitCode}; waiting for a change"); }
                                catch (InvalidOperationException) { }
                            };
                        }
                        slot = 1 - slot;
                    }
                    else BuildStatus.Say("Waiting", "for a change");
                }
                // until a source changed, and held still
                while (Volatile.Read(ref stopping) == 0)
                {
                    Thread.Sleep(WatchPoll);
                    if (WatchedState(programs) == seen) continue;
                    string now;
                    do { now = WatchedState(programs); Thread.Sleep(WatchSettle); } while (WatchedState(programs) != now);
                    break;
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= interrupted;
            Stop();
            if (run)
                foreach (var program in programs)
                    foreach (var name in WatchSlots)
                    {
                        var file = Pipeline.SuffixedExecutable(program, profile, target, name);
                        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
        }
        return 0;
    }

    /// <summary>What the sources of the programs look like now: each file's name, size and time. A change in any of them is a change.</summary>
    private static string WatchedState(List<Project> programs) =>
        string.Join("\n", programs.SelectMany(Pipeline.WatchedFiles).Distinct().OrderBy(f => f, StringComparer.Ordinal).Select(file =>
        {
            try { var info = new FileInfo(file); return info.Exists ? $"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : file + "|gone"; }
            catch (IOException) { return file + "|busy"; }
        }));
}
