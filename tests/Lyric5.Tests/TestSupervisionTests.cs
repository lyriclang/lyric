namespace Lyric5.Tests;

/// <summary>
/// The loop around a test program that ends without its count (<see cref="Lyric5.Build.TestRun.Supervise"/>): the program is given, so that what it
/// does at each start is what it leaves in its state file and how it ends. The runs of the real program are in <see cref="TestCommandTests"/>.
/// </summary>
public class TestSupervisionTests
{
    /// <summary>The loop around the test program, with the program given: what it does at each start is what it left in its state file and
    /// how it ended.</summary>
    private static (int Exit, List<string> Said, List<Dictionary<string, string>> Starts) Supervised(
        params (int Exit, bool Closed, string? State)[] runs)
    {
        var state = Path.Combine(Path.GetTempPath(), "lyric-supervise-" + Guid.NewGuid().ToString("n") + ".state");
        var environment = new Dictionary<string, string>();
        var said = new List<string>();
        var starts = new List<Dictionary<string, string>>();
        var at = 0;
        try
        {
            var exit = Lyric5.Build.TestRun.Supervise(state, environment, () =>
            {
                starts.Add(new Dictionary<string, string>(environment));
                var run = runs[Math.Min(at++, runs.Length - 1)];
                if (run.State is null) File.Delete(state); else File.WriteAllText(state, run.State);
                return (run.Exit, run.Closed);
            }, said.Add);
            return (exit, said, starts);
        }
        finally { File.Delete(state); }
    }

    [Fact]
    public void A_program_that_ends_before_its_first_test_or_after_its_last_fails_the_run_once()
    {
        // no state file: it ended before a test came
        var (before, said, starts) = Supervised((0, false, null));
        Assert.Equal(1, before);
        Assert.Single(starts);
        Assert.Contains("ended with exit code 0 before it reported its count", Assert.Single(said));
        // a state file with no test in it: the tests were over, the count was not written
        var (after, saidAfter, startsAfter) = Supervised((0, false, "5 3 1 0"));
        Assert.Equal(1, after);
        Assert.Single(startsAfter);
        Assert.Contains("before it reported its count", Assert.Single(saidAfter));
    }

    [Fact]
    public void A_program_that_ends_in_a_test_is_started_again_with_its_exit_code_and_no_further_than_it_came()
    {
        // it ends in the first test, the next process ends in the third, the last one comes to its count
        var (exit, said, starts) = Supervised((0, false, "1 0 0 0\nrunning 0"), (3, false, "3 1 1 0\nrunning 2"), (1, true, "4 2 1 0"));
        Assert.Equal(1, exit);
        Assert.Empty(said);
        Assert.Equal(3, starts.Count);
        Assert.False(starts[0].ContainsKey(Lyric5.Build.TestRun.EndedVariable));
        Assert.Equal("0", starts[1][Lyric5.Build.TestRun.EndedVariable]);
        Assert.Equal("3", starts[2][Lyric5.Build.TestRun.EndedVariable]);
        // a test that ends the process with the exit of a restart is a test that ended it
        var (own, saidOwn, startsOwn) = Supervised((75, false, "1 0 0 0\nrunning 0"), (0, true, "1 1 0 0"));
        Assert.Equal(0, own);
        Assert.Empty(saidOwn);
        Assert.Equal("75", startsOwn[1][Lyric5.Build.TestRun.EndedVariable]);
    }

    [Theory]
    [InlineData(130)]
    [InlineData(143)]
    [InlineData(-1073741510)]
    public void A_program_that_an_interrupt_ended_ends_the_run_and_is_not_started_again(int code)
    {
        var (exit, said, starts) = Supervised((code, false, "1 0 0 0\nrunning 0"));
        Assert.Equal(code, exit);
        Assert.Single(starts);
        Assert.Empty(said);
    }

    [Fact]
    public void A_program_that_ends_again_in_the_same_place_does_not_start_again_for_ever()
    {
        var (exit, said, starts) = Supervised((0, false, "1 0 0 0\nrunning 0"));
        Assert.Equal(1, exit);
        Assert.Equal(2, starts.Count);
        Assert.Contains("again, no further than before", Assert.Single(said));
        // a test that outlived its time asks for the restart with no test in its file
        var (timed, saidTimed, startsTimed) = Supervised((75, false, "2 1 1 0"), (0, true, "2 2 1 0"));
        Assert.Equal(0, timed);
        Assert.Empty(saidTimed);
        Assert.False(startsTimed[1].ContainsKey(Lyric5.Build.TestRun.EndedVariable));
    }
}
