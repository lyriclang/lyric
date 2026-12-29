using System.Diagnostics;
using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5;

public static partial class Program
{
    // --- doctor ---------------------------------------------------------------------------------

    /// <summary>One thing <c>lyric doctor</c> looked at: what it is, what it found, and — where it
    /// found a problem — what to do.</summary>
    private sealed record Finding(string What, string Said, bool Problem, string? Advice = null, bool Note = false);

    /// <summary>
    /// <c>lyric doctor</c>: looks at what a build needs and says what is wrong, where
    /// <c>lyric env</c> only says what is set — the C compiler found, of the version this toolchain
    /// is tested with, and able to compile; the home and the cache writable; the default toolchain
    /// installed and on the PATH; no process of another installed toolchain still running (a note, not a problem). Exit 1
    /// where anything is wrong.
    /// </summary>
    private static int Doctor(string[] args)
    {
        if (Verbs.Read(Verbs.Find("doctor")!, args, Unknown, out var unread) is not { } parsed) return unread;
        if (parsed.Words.Count > 0 || parsed.Rest is not null)
            return Unknown($"'doctor' takes no words, got '{(parsed.Words.Count > 0 ? parsed.Words[0] : "--")}'");
        var home = ToolchainHome.ForUser();
        var found = new List<Finding>
        {
            new("toolchain", $"lyric {DisplayVersion()} in {ToolchainHome.Running(AppContext.BaseDirectory)}", false),
        };
        found.AddRange(DoctorCompiler());
        found.Add(DoctorCpu());
        found.Add(DoctorWritable("home", home.Root, "set LYRIC_HOME to a directory you may write to"));
        found.Add(DoctorWritable("cache", UserCache.Root, "set LYRIC_CACHE to a directory you may write to"));
        found.AddRange(DoctorDefault(home));
        found.AddRange(DoctorDebugger(home));
        found.AddRange(DoctorServers(home));

        foreach (var finding in found)
        {
            Console.Out.WriteLine($"  {(finding.Problem ? "problem" : finding.Note ? "note   " : "ok     ")}  {finding.What,-10}  {finding.Said}");
            if (finding.Advice is not null) Console.Out.WriteLine($"{"",23}= help: {finding.Advice}");
        }
        var problems = found.Count(f => f.Problem);
        Console.Out.WriteLine(problems == 0 ? "no problems found" : problems == 1 ? "1 problem found" : $"{problems} problems found");
        return problems == 0 ? 0 : 1;
    }

    /// <summary>The level of x86-64 this machine's CPU reaches, which says what <c>targetCpu</c>
    /// may name for what runs here.</summary>
    private static Finding DoctorCpu()
    {
        const string rule = "a build is for the baseline CPU of its target unless targetCpu names more";
        var target = Target.Host;
        if (target.Arch != "x86_64") return new Finding("cpu", $"{target.Arch}; {rule}", false);
        var level = TargetCpus.HostLevel;
        return new Finding("cpu", $"{(level == 1 ? "x86-64" : $"x86-64-v{level}")}; {rule}", false);
    }

    /// <summary>The C compiler: found, the version this toolchain is tested with, and able to
    /// compile a unit of C.</summary>
    private static IEnumerable<Finding> DoctorCompiler()
    {
        const string install = "lyric toolchain install zig installs the one this toolchain is tested with";
        var chosen = Environment.GetEnvironmentVariable("LYRIC_CC");
        var compiler = CCompiler.Locate(out var unstarted);
        if (compiler is null)
        {
            yield return new Finding("compiler",
                unstarted?.Message
                    ?? (string.IsNullOrWhiteSpace(chosen) ? "no C compiler found" : $"LYRIC_CC names '{chosen}', and it is not a compiler found"),
                true, install + "; or put zig, clang or gcc on the PATH");
            yield break;
        }
        yield return new Finding("compiler", $"{compiler}", false);
        if (compiler.Kind == CCompilerKind.Zig && !SameZig(compiler.Version, LyricHome.ZigVersion))
            yield return new Finding("zig", $"this toolchain is tested with zig {LyricHome.ZigVersion}; {compiler.Version} is what is found", true, install);

        // the proof is a compilation: a compiler that starts may still not write its own cache
        var dir = Path.Combine(Path.GetTempPath(), $"lyric-doctor-{Environment.ProcessId}-{Guid.NewGuid():N}");
        string? failure = null;
        try
        {
            Directory.CreateDirectory(dir);
            var source = Path.Combine(dir, "probe.c");
            File.WriteAllText(source, "int main(void) { return 0; }\n");
            var arguments = new List<string>();
            if (compiler.Kind == CCompilerKind.Zig) arguments.Add("cc");
            arguments.AddRange(["-c", source, "-o", Path.Combine(dir, "probe.o")]);
            var result = ProcessRunner.Run(compiler.Path, arguments, TimeSpan.FromSeconds(120), dir);
            if (result.ExitCode != 0) failure = (result.Stderr + result.Stdout).Trim().Split('\n')[0];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            failure = e.Message;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        yield return failure is null
            ? new Finding("compiles", "a C unit compiles", false)
            : new Finding("compiles", $"a C unit does not compile: {failure}", true, "run the compiler by hand on a small C file to see why");
    }

    /// <summary>The debugger <c>lyric dap</c> runs behind itself, on Windows, where it is the lldb the toolchain
    /// installs: the one <c>LYRIC_LLDB_DAP</c> names, else the installed one — no lldb is a note, as debugging is
    /// not what a build needs. Elsewhere the system's lldb is the debugger and nothing is said.</summary>
    private static IEnumerable<Finding> DoctorDebugger(ToolchainHome home)
    {
        if (!OperatingSystem.IsWindows()) yield break;
        var install = $"lyric toolchain install lldb installs lldb {LldbPin.Current.Version}, the one this toolchain debugs with";
        var named = Environment.GetEnvironmentVariable("LYRIC_LLDB_DAP");
        if (!string.IsNullOrWhiteSpace(named))
        {
            yield return File.Exists(named)
                ? new Finding("debugger", $"LYRIC_LLDB_DAP names {named}", false)
                : new Finding("debugger", $"LYRIC_LLDB_DAP names '{named}', and it is not a file", true, "unset it, or name an lldb-dap that exists");
            yield break;
        }
        var version = LldbPin.Current.Version;
        if (home.IsLldbInstalled(version))
        {
            yield return new Finding("debugger", $"lldb {version} in {LyricHome.LldbDirectory(home.Root, version)}", false);
            yield break;
        }
        var other = Directory.Exists(Path.Combine(home.Root, "lldb"))
            ? Directory.EnumerateDirectories(Path.Combine(home.Root, "lldb")).Select(Path.GetFileName).OfType<string>().FirstOrDefault(home.IsLldbInstalled)
            : null;
        yield return other is not null
            ? new Finding("debugger", $"lldb {other} is installed, and this toolchain debugs with {version}", false, install, Note: true)
            : new Finding("debugger", "no lldb installed: lyric dap has no debugger here", false, install, Note: true);
    }

    /// <summary>Whether the zig <paramref name="found"/> is the <paramref name="pinned"/> version —
    /// a development build of it (<c>0.16.0-dev…</c>) is not.</summary>
    private static bool SameZig(string found, string pinned) => found == pinned;

    /// <summary>A directory that exists or can be made, and that a file can be written in.</summary>
    private static Finding DoctorWritable(string what, string directory, string advice)
    {
        try
        {
            // nothing is made for the look of it: a directory that is not there yet is made on first use
            if (!Directory.Exists(directory)) return new Finding(what, $"{directory} (not made yet)", false);
            var probe = Path.Combine(directory, $".doctor-{Environment.ProcessId}-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return new Finding(what, directory, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Finding(what, $"{directory} cannot be written to: {e.Message}", true, advice);
        }
    }

    /// <summary>The default toolchain: named by a config the toolchain reads, installed, and the
    /// one the <c>bin</c> link on the PATH leads to.</summary>
    private static IEnumerable<Finding> DoctorDefault(ToolchainHome home)
    {
        string? chosen;
        Finding? broken = null;
        try { chosen = home.Default(); }
        catch (ToolchainException refused)
        {
            chosen = null;
            broken = new Finding("default", refused.Message, true, refused.Help.FirstOrDefault());
        }
        if (broken is not null) { yield return broken; yield break; }
        if (chosen is null)
        {
            yield return new Finding("default", "no default toolchain is set", false);
            yield break;
        }
        if (!home.IsInstalled(chosen))
        {
            yield return new Finding("default", $"config.toml names lyric {chosen}, which is not installed", true, "lyric toolchain install " + chosen + " — or: lyric toolchain default <version>");
            yield break;
        }
        yield return new Finding("default", $"lyric {chosen}", false);
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(Path.TrimEndingDirectorySeparator(p), home.Bin, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        yield return onPath
            ? new Finding("path", $"{home.Bin} is on the PATH", false)
            : new Finding("path", $"{home.Bin} is not on the PATH, so 'lyric' is not the default toolchain's", true, $"add {home.Bin} to the PATH");
    }

    /// <summary>Language servers and other processes of an installed toolchain that is not the
    /// default: an editor that started one before an update keeps it, and with it the old
    /// version's files.</summary>
    private static IEnumerable<Finding> DoctorServers(ToolchainHome home)
    {
        string? chosen;
        try { chosen = home.Default(); } catch (ToolchainException) { yield break; }
        var ownTree = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home.Toolchains)) + Path.DirectorySeparatorChar;
        var old = new List<string>();
        foreach (var (id, path) in RunningPrograms())
        {
            if (id == Environment.ProcessId) continue;
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(ownTree, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
            var version = full[ownTree.Length..].Split(Path.DirectorySeparatorChar, 2)[0];
            if (version != chosen && !version.StartsWith('.')) old.Add($"lyric {version} (pid {id})");
        }
        yield return old.Count == 0
            ? new Finding("servers", "no process of another toolchain runs", false)
            : new Finding("servers", $"{string.Join(", ", old)} still run{(old.Count == 1 ? "s" : "")}; the default is lyric {chosen}", false,
                "often wanted — a package that asks for another version starts that version's compiler and server; until it ends, 'lyric toolchain remove' of that version is refused", Note: true);
    }

    /// <summary>The processes and the files they run: on Linux every <c>/proc/&lt;pid&gt;/exe</c>
    /// there is — what a toolchain's file is called there is the file's, not the process list's
    /// name for it —; elsewhere the processes named <c>lyric</c>.</summary>
    private static IEnumerable<(int Id, string Path)> RunningPrograms()
    {
        if (OperatingSystem.IsLinux() && Directory.Exists("/proc"))
        {
            foreach (var entry in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(System.IO.Path.GetFileName(entry), out var id)) continue;
                string? target = null;
                try { target = new FileInfo(System.IO.Path.Combine(entry, "exe")).ResolveLinkTarget(returnFinalTarget: true)?.FullName; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                if (target is not null) yield return (id, target);
            }
            yield break;
        }
        foreach (var process in Process.GetProcessesByName(ToolchainHome.BinaryName))
        {
            using (process)
            {
                string? path;
                try { path = process.MainModule?.FileName; }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { continue; }
                if (path is not null) yield return (process.Id, path);
            }
        }
    }
}
