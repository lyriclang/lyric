using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Lyric5.Tests;

/// <summary>
/// The output of a program that runs while its test talks to it, each stream read on a thread of its
/// own. Not with <c>ReadLineAsync</c>: that read completes on .NET's thread pool, which the tests
/// running beside this one can keep busy, and a line that had come then counts as none. Where no line
/// comes, the failure says what the program was doing.
/// </summary>
internal sealed class ProgramOutput
{
    private readonly Process _program;
    private readonly BlockingCollection<string> _lines = [];
    private readonly StringBuilder _errors = new();

    public ProgramOutput(Process program)
    {
        _program = program;
        Read(program.StandardOutput, _lines.Add, _lines.CompleteAdding);
        Read(program.StandardError, line => { lock (_errors) _errors.AppendLine(line); }, () => { });
    }

    /// <summary>The next line of its stdout, or null once that is closed and read.</summary>
    public string? Line()
    {
        if (_lines.TryTake(out var line, TimeSpan.FromSeconds(30))) return line;
        Assert.True(_lines.IsCompleted, $"no line within 30 s\n{State()}");
        return null;
    }

    /// <summary>What is left of its stdout, up to the end.</summary>
    public string Rest()
    {
        var rest = new StringBuilder();
        while (Line() is { } line) rest.Append(line).Append('\n');
        return rest.ToString();
    }

    /// <summary>Whether it runs; on Linux its pending, blocked and caught signals and where each of its
    /// threads is, as <c>/proc</c> shows them; and what it wrote to stderr.</summary>
    public string State()
    {
        var state = new StringBuilder();
        state.AppendLine(_program.HasExited ? $"the program ended with {_program.ExitCode}" : $"the program runs, pid {_program.Id}");
        var proc = $"/proc/{_program.Id}";
        if (!_program.HasExited && Directory.Exists(proc))
        {
            string[] shown = ["State", "SigPnd", "ShdPnd", "SigBlk", "SigCgt"];
            foreach (var line in ReadProc(proc + "/status").Split('\n'))
                if (shown.Any(line.StartsWith))
                    state.AppendLine(line);
            foreach (var task in Directory.GetDirectories(proc + "/task"))
                state.AppendLine($"thread {Path.GetFileName(task)}: wchan {ReadProc(task + "/wchan")}, stat {ReadProc(task + "/stat")}");
        }
        lock (_errors) state.Append("stderr: ").Append(_errors);
        return state.ToString();
    }

    private static string ReadProc(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"<{e.Message}>"; }
    }

    private static void Read(StreamReader from, Action<string> add, Action end) =>
        new Thread(() =>
        {
            // the test disposes of the program while this may still read: no error of the test's
            try { while (from.ReadLine() is { } line) add(line); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            finally { end(); }
        }) { IsBackground = true }.Start();
}
