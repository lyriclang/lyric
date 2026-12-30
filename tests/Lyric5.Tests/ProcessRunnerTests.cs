using System.Text.RegularExpressions;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>Programs of the system that write much, or wait: what the runner is tried with.</summary>
internal static class Children
{
    /// <summary>Writes a file of <paramref name="lines"/> lines to standard output, far more than
    /// a pipe holds.</summary>
    public static (string File, string[] Arguments, string Text) Writing(int lines)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lyric5-runner-{Guid.NewGuid():N}.txt");
        var text = string.Concat(Enumerable.Range(0, lines).Select(i => $"line {i} of what the child writes\n"));
        File.WriteAllText(path, text);
        return OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/d", "/c", "type", path], text)
            : ("/bin/cat", [path], text);
    }

    /// <summary>Writes a line at once and then stays for half a minute.</summary>
    public static (string File, string[] Arguments) Staying() => OperatingSystem.IsWindows()
        ? ("cmd.exe", ["/d", "/c", "echo started& ping -n 30 127.0.0.1 >nul"])
        : ("/bin/sh", ["-c", "echo started; sleep 30"]);
}

/// <summary>
/// <c>ProcessRunner.Run</c> as the toolchain and the tests start every tool and program: the child
/// reads an empty input whatever the caller's is. The shell command is POSIX; Windows does not run it.
/// </summary>
public class ProcessRunnerTests
{
    [Fact]
    public void A_child_that_reads_its_input_finds_it_empty()
    {
        if (OperatingSystem.IsWindows()) return;
        // A cat on an open input would wait for ever: the limit, not a stopwatch, says it did not.
        var result = ProcessRunner.Run("/bin/sh", ["-c", "cat; echo done"], TimeSpan.FromMinutes(2));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done\n", result.Stdout);
    }

    [Fact]
    public void A_child_that_does_not_end_is_described_before_it_is_killed()
    {
        var (file, arguments) = Children.Staying();
        var message = Assert.Throws<TimeoutException>(() => ProcessRunner.Run(file, arguments, TimeSpan.FromSeconds(3)))
            .Message.Replace("\r\n", "\n");

        Assert.Contains("did not finish within 3 s", message);
        Assert.Contains("before it was killed:", message);
        Assert.Matches(new Regex(@"process \d+, age \d"), message);
        Assert.Matches(new Regex(@"CPU time \d"), message);
        // macOS need not let a process read another's threads; the description says so there
        Assert.True(Regex.IsMatch(message, @"\d+ threads\n  thread \d+: ")
            || OperatingSystem.IsMacOS() && message.Contains("threads not known: this system does not list another process's threads",
                StringComparison.Ordinal), message);
        Assert.Matches(new Regex(@"read so far: stdout [1-9]\d* bytes, stderr 0 bytes"), message);
        Assert.Matches(new Regex(@"thread pool: \d+ threads, \d+ of \d+ free, \d+ work items queued"), message);
        Assert.Contains("--- stdout, its last lines:\nstarted", message);
    }

    [Fact]
    public void Lines_are_passed_on_and_all_of_them_before_the_exit_code()
    {
        var (file, arguments, text) = Children.Writing(5000);
        var lines = new List<string>();

        var exit = ProcessRunner.Stream(file, arguments, lines.Add, _ => { });

        Assert.Equal(0, exit);
        Assert.Equal(text.TrimEnd('\n').Split('\n'), lines);
    }

    /// <summary>A caller's callback that throws — a closed console, a full disk — ends neither the
    /// reading nor the wait: the child is read to its end, and the caller gets the exception.</summary>
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(ObjectDisposedException))]
    public void A_callback_that_throws_reaches_the_caller_after_the_child_ended(Type thrown)
    {
        var (file, arguments, _) = Children.Writing(5000);
        var calls = 0;
        Exception? caught = null;
        // A thread of the test's own: the test fails, and does not hang, where the child is not read.
        var run = new Thread(() =>
        {
            caught = Record.Exception(() => ProcessRunner.Stream(file, arguments,
                _ =>
                {
                    calls++;
                    throw (Exception)Activator.CreateInstance(thrown, "the console is gone")!;
                },
                _ => { }));
        }) { IsBackground = true };
        run.Start();

        Assert.True(run.Join(TimeSpan.FromSeconds(20)), "the child did not end: nobody read what it wrote");
        Assert.IsType(thrown, caught);
        Assert.Equal(1, calls);
    }
}

[Collection(nameof(FullThreadPool))]
public class ProcessRunnerOnAFullPoolTests
{
    /// <summary>
    /// Every thread of the pool busy: the child still ends, because what it writes is read by
    /// threads of the runner's own. Read by the pool, it waited in its write to the full pipe
    /// until the time limit killed it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_busy_thread_pool_does_not_stop_a_child_that_writes_much(bool lineByLine)
    {
        var (file, arguments, text) = Children.Writing(5000);
        // Not disposed: blocked work the pool has not started yet waits on it after the test returns.
        var release = new ManualResetEventSlim();
        for (var i = 0; i < 2000; i++)
            ThreadPool.UnsafeQueueUserWorkItem(_ => release.Wait(), null);
        try
        {
            var lines = 0;
            var exit = -1;
            // A thread of the test's own: the test fails, and does not hang, where nobody reads.
            var run = new Thread(() =>
            {
                if (lineByLine)
                {
                    exit = ProcessRunner.Stream(file, arguments, _ => lines++, _ => { });
                }
                else
                {
                    var result = ProcessRunner.Run(file, arguments, TimeSpan.FromSeconds(60));
                    lines = result.Stdout.Count(c => c == '\n');
                    exit = result.ExitCode;
                }
            }) { IsBackground = true };
            run.Start();

            Assert.True(run.Join(TimeSpan.FromSeconds(20)), "the child did not end: nobody read what it wrote");
            Assert.Equal(0, exit);
            Assert.Equal(text.Count(c => c == '\n'), lines);
        }
        finally
        {
            release.Set();
        }
    }
}
