using System.Diagnostics;
using Xunit.Abstractions;

namespace Lyric5.Tests;

/// <summary>Measure branch only: with the thread pool full, what does each way of reading a line see?</summary>
public class PoolFullProbe(ITestOutputHelper log)
{
    private static Process Says() => Process.Start(new ProcessStartInfo("sh")
    {
        ArgumentList = { "-c", "sleep 3; echo one; exec sleep 60" },
        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
    })!;

    [Fact]
    public void With_the_pool_full()
    {
        ThreadPool.GetMaxThreads(out var max, out var io);
        var cores = Environment.ProcessorCount;
        var gate = new ManualResetEventSlim();  // not disposed: queued items reach it late
        using var old = Says();
        using var fresh = Says();
        try
        {
            Assert.True(ThreadPool.SetMinThreads(cores, cores) && ThreadPool.SetMaxThreads(cores, io));
            for (var i = 0; i < cores * 8; i++) ThreadPool.UnsafeQueueUserWorkItem(_ => gate.Wait(), null);
            Thread.Sleep(500);

            // both reads begin before either line is written
            var watch = Stopwatch.StartNew();
            var read = old.StandardOutput.ReadLineAsync();
            var output = new ProgramOutput(fresh);
            log.WriteLine($"both reads begun, the old one complete: {read.IsCompleted}");

            var line = output.Line();
            log.WriteLine($"a thread of its own: '{line}' after {watch.ElapsedMilliseconds} ms, pool {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} waiting");

            var got = read.Wait(TimeSpan.FromSeconds(10));
            log.WriteLine($"ReadLineAsync: completed {got} after {watch.ElapsedMilliseconds} ms");

            Assert.False(got);
            Assert.Equal("one", line);
        }
        finally
        {
            gate.Set();
            ThreadPool.SetMaxThreads(max, io);
            old.Kill();
            fresh.Kill();
        }
    }
}
