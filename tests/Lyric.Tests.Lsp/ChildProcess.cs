using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Lyric.Tests.Lsp;

/// <summary>
/// A process a test starts and waits for. Its streams are read on threads of their own —
/// <c>ReadToEndAsync</c> needs a free thread of the pool, and a child whose pipe nobody reads stops at
/// its next write. Where it does not end in time, the failure says what it had written and which
/// processes were alive, and the child and what it started are ended.
/// </summary>
internal static class ChildProcess
{
    internal static (int Exit, string Out) Run(string file, string[] arguments, TimeSpan limit)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        var started = Stopwatch.StartNew();
        using var process = Process.Start(info)!;
        var output = Reading.Of(process.StandardOutput);
        var error = Reading.Of(process.StandardError);
        var command = $"{file} {string.Join(' ', arguments)}";

        if (!process.WaitForExit(limit))
        {
            var report = Report($"the process did not end within {limit}: {command}", process.Id, output, error);
            End(process);
            Assert.Fail(report);
        }
        // the streams close with the last process that holds them, which may be one the child started
        if (!output.Ended(TimeSpan.FromMinutes(1)) || !error.Ended(TimeSpan.FromMinutes(1)))
            Assert.Fail(Report($"the process ended with {process.ExitCode} after {started.Elapsed}, its output stayed open: {command}",
                process.Id, output, error));
        if (Environment.GetEnvironmentVariable("LYRIC_BUILD_LOG") is { Length: > 0 } log)
            File.AppendAllText(log, $"==== {DateTime.UtcNow:HH:mm:ss} took {started.Elapsed} {command}\n{output.Text}{error.Text}\n");
        return (process.ExitCode, (output.Text + error.Text).Replace("\r\n", "\n"));
    }

    private static void End(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    private static string Report(string what, int child, Reading output, Reading error)
    {
        var report = new StringBuilder(what);
        report.Append("\n--- processes (pid, parent, seconds of CPU, command): the child's, then other builds'\n").Append(Processes(child));
        report.Append("\n--- its stdout so far\n").Append(output.Text);
        report.Append("\n--- its stderr so far\n").Append(error.Text);
        return report.ToString();
    }

    /// <summary>The child and what descends from it, then the other processes that build: a lock of
    /// the shared caches is held by one of those, if by any.</summary>
    private static string Processes(int child)
    {
        var all = List();
        if (all.Count == 0) return "(could not be listed)";
        var mine = new HashSet<int> { child };
        while (all.Where(p => mine.Contains(p.Parent) && mine.Add(p.Id)).Count() > 0) { }
        var others = all.Where(p => !mine.Contains(p.Id) && (p.Command.Contains("zig", StringComparison.OrdinalIgnoreCase)
            || p.Command.Contains("lyric.dll", StringComparison.OrdinalIgnoreCase)));
        return string.Join('\n', all.Where(p => mine.Contains(p.Id)).Select(Line))
            + "\n--\n" + string.Join('\n', others.Take(40).Select(Line));

        static string Line((int Id, int Parent, string Cpu, string Command) p) =>
            $"{p.Id} {p.Parent} {p.Cpu} {(p.Command.Length > 400 ? p.Command[..400] + " …" : p.Command)}";
    }

    private static List<(int Id, int Parent, string Cpu, string Command)> List()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell", ["-NoProfile", "-NonInteractive", "-Command",
                "Get-CimInstance Win32_Process | ForEach-Object { '{0}|{1}|{2}|{3} {4}' -f $_.ProcessId, $_.ParentProcessId, " +
                "[int](($_.KernelModeTime + $_.UserModeTime) / 10000000), $_.Name, $_.CommandLine }"])
            : new ProcessStartInfo("sh", ["-c", "ps -A -o pid= -o ppid= -o time= -o command= | awk '{ p=$1; q=$2; t=$3; $1=$2=$3=\"\"; print p\"|\"q\"|\"t\"|\"$0 }'"]);
        info.RedirectStandardOutput = true;
        info.UseShellExecute = false;
        var found = new List<(int, int, string, string)>();
        try
        {
            using var lister = Process.Start(info)!;
            var listed = Reading.Of(lister.StandardOutput);
            if (!lister.WaitForExit(TimeSpan.FromMinutes(1))) End(lister);
            listed.Ended(TimeSpan.FromSeconds(10));
            foreach (var line in listed.Text.Split('\n'))
            {
                var part = line.TrimEnd('\r').Split('|', 4);
                if (part.Length == 4 && int.TryParse(part[0], CultureInfo.InvariantCulture, out var id)
                    && int.TryParse(part[1], CultureInfo.InvariantCulture, out var parent))
                    found.Add((id, parent, part[2], part[3].Trim()));
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        return found;
    }

    /// <summary>A stream read on a thread of its own, and what it has given so far.</summary>
    private sealed class Reading
    {
        private readonly StringBuilder _text = new();
        private readonly Thread _thread;

        private Reading(StreamReader from) => _thread = new Thread(() =>
        {
            var block = new char[4096];
            // blocks, not lines: a line half written when the time is up is part of the report
            try
            {
                int read;
                while ((read = from.Read(block, 0, block.Length)) > 0)
                    lock (_text) _text.Append(block, 0, read);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }) { IsBackground = true };

        public static Reading Of(StreamReader from)
        {
            var reading = new Reading(from);
            reading._thread.Start();
            return reading;
        }

        public bool Ended(TimeSpan limit) => _thread.Join(limit);

        public string Text
        {
            get { lock (_text) return _text.ToString(); }
        }
    }
}
