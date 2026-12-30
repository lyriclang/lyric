using System.Collections.Concurrent;
using System.Diagnostics;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyric run --watch</c> as a process: the program runs, runs again after an edit, and where an edit does not build, says why and
/// leaves it at that until the next one does. What it prints is what the program prints, in the order the edits came in.
/// </summary>
[Collection("console")]
public class WatchLoopTests
{
    private static string Program(string word) => $"import std.io {{ println }};\n\nfn main(): void {{\n    println(\"{word}\");\n}}\n";

    [Fact]
    public void Run_watch_runs_the_program_again_after_each_edit_that_builds_and_says_what_an_edit_that_does_not_build_lacks()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", Program("one")));
        var lines = new ConcurrentQueue<string>();
        var errors = new ConcurrentQueue<string>();
        var dll = typeof(Lyric5.Program).Assembly.Location;
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(dll);
        foreach (var word in new[] { "run", "--watch", "-C", dir }) info.ArgumentList.Add(word);
        using var watch = Process.Start(info)!;
        watch.OutputDataReceived += (_, e) => { if (e.Data is not null) lines.Enqueue(e.Data); };
        watch.ErrorDataReceived += (_, e) => { if (e.Data is not null) errors.Enqueue(e.Data); };
        watch.BeginOutputReadLine();
        watch.BeginErrorReadLine();
        try
        {
            void WaitFor(Func<bool> done, string what)
            {
                var until = DateTime.UtcNow.AddMinutes(4);
                while (!done())
                {
                    Assert.False(watch.HasExited, $"the watch ended while it waited for {what}:\n{string.Join("\n", errors)}");
                    Assert.True(DateTime.UtcNow < until, $"nothing came of {what}:\n{string.Join("\n", errors)}");
                    Thread.Sleep(200);
                }
            }
            void Edit(string text) => File.WriteAllText(Path.Combine(dir, "src", "main.lyr"), text);

            WaitFor(() => lines.Contains("one"), "the first run");
            // the first program ends by itself; the next edit starts the next
            Edit(Program("two"));
            WaitFor(() => lines.Contains("two"), "the run after an edit");
            var said = errors.Count;
            Edit(Program("three").Replace("println(\"three\")", "println(1 + \"x\")"));
            WaitFor(() => errors.Skip(said).Any(e => e.Contains("LYR-SEM0003")), "the findings of an edit that does not build");
            Assert.DoesNotContain("three", lines);
            Edit(Program("three"));
            WaitFor(() => lines.Contains("three"), "the run after the repair");
            Assert.Equal(["one", "two", "three"], lines.ToArray());
        }
        finally
        {
            if (!watch.HasExited) watch.Kill(entireProcessTree: true);
            watch.WaitForExit(10000);
        }
    }
}
