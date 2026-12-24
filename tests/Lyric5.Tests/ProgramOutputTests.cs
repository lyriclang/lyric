using System.Diagnostics;

namespace Lyric5.Tests;

/// <summary>What <see cref="ProgramOutput"/> says of a program that sends no further line: without
/// this the report is first read on the day it is needed. Linux, whose <c>/proc</c> it reads.</summary>
public class ProgramOutputTests
{
    [Fact]
    public void A_silent_program_is_described()
    {
        if (!OperatingSystem.IsLinux()) return;
        var start = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("echo wrong >&2; echo one; exec sleep 60");
        using var program = Process.Start(start)!;
        try
        {
            var output = new ProgramOutput(program);
            Assert.Equal("one", output.Line());
            // stderr has a thread of its own: its line may come after stdout's
            Assert.True(SpinWait.SpinUntil(() => output.State().Contains("stderr: wrong"), TimeSpan.FromSeconds(30)), output.State());
            var state = output.State();
            Assert.Contains($"the program runs, pid {program.Id}", state);
            Assert.Contains("SigBlk", state);
            Assert.Contains($"thread {program.Id}: wchan ", state);
        }
        finally
        {
            program.Kill();
        }
    }
}
