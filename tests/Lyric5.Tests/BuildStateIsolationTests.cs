using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// Two builds in one process (the tests run several) do not share state: the status lines' writer
/// and the C build's <c>-v</c>, <c>-j</c> and <c>--no-cache</c> belong to the build's own flow of
/// execution (lyric#801, lyric#876), and the summary may be read while a worker ends a step.
/// </summary>
public class BuildStateIsolationTests
{
    [Fact]
    public async Task One_builds_settings_are_not_seen_by_another()
    {
        var other = new TaskCompletionSource();
        var set = new TaskCompletionSource();
        // the second flow starts before the first sets anything, as a build of another test class would
        var seen = Task.Run(async () =>
        {
            await set.Task;
            return (BuildStatus.Writer is null, BuildStatus.Verbose, CBuild.Fresh, CBuild.Jobs, CBuild.Echo is null);
        });
        var says = Task.Run(async () =>
        {
            await set.Task;
            BuildStatus.SayVerbose("Compiled", "u0.c (u0.c) 0.06s");
        });
        var text = new StringWriter();
        BuildStatus.Writer = text;
        BuildStatus.Verbose = true;
        CBuild.Fresh = true;
        CBuild.Jobs = 3;
        CBuild.Echo = text;
        try
        {
            set.SetResult();
            var (noWriter, verbose, fresh, jobs, noEcho) = await seen;
            Assert.True(noWriter, "the other build has no status writer");
            Assert.False(verbose);
            Assert.False(fresh);
            Assert.Null(jobs);
            Assert.True(noEcho);
            // and it says nothing into this build's lines
            await says;
            Assert.Equal("", text.ToString());
            // while this build's own workers do (the flow reaches the threads it starts)
            await Task.Run(() => BuildStatus.SayVerbose("Compiled", "u1.c"));
            Assert.Contains("Compiled", text.ToString());
        }
        finally { BuildStatus.Reset(); CBuild.Echo = null; CBuild.Jobs = null; CBuild.Fresh = false; }
        other.SetResult();
    }

    /// <summary>How many C units are compiled side by side has a bound also without <c>-j</c>.</summary>
    [Fact]
    public void As_many_units_at_once_as_there_are_processors_or_as_j_says()
    {
        try
        {
            CBuild.Jobs = null;
            Assert.Equal(Environment.ProcessorCount, CBuild.AtOnce);
            CBuild.Jobs = 3;
            Assert.Equal(3, CBuild.AtOnce);
        }
        finally { CBuild.Jobs = null; }
    }

    /// <summary>What <c>check --timings</c> lists comes from its own steps: a C step another build
    /// ends must not appear as <c>cc</c> in it (seen on Windows in <c>TimingsTests</c>).</summary>
    [Fact]
    public async Task Another_builds_steps_do_not_appear_in_this_builds_timings()
    {
        var go = new TaskCompletionSource();
        var other = Task.Run(async () =>
        {
            await go.Task;
            BuildStatus.Begin("Compiling", "1 C unit of other").Dispose();
        });
        BuildStatus.Timings = true;
        try
        {
            go.SetResult();
            await other;
            Assert.DoesNotContain(BuildStatus.Report().Phases, p => p.Phase == "cc");
            BuildStatus.Begin("Compiling", "1 C unit of this").Dispose();
            Assert.Contains(BuildStatus.Report().Phases, p => p.Phase == "cc");
        }
        finally { BuildStatus.Reset(); }
    }

    [Fact]
    public void The_summary_may_be_read_while_a_worker_ends_a_step()
    {
        BuildStatus.Writer = new StringWriter();
        BuildStatus.Live = false;
        try
        {
            var worker = Task.Run(() =>
            {
                for (var i = 0; i < 40000; i++) BuildStatus.Begin("Compiling", "x").Dispose();
            });
            while (!worker.IsCompleted) BuildStatus.Summary();
            worker.Wait();
        }
        finally { BuildStatus.Reset(); }
    }
}
