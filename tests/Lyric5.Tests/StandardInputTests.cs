using System.Diagnostics;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A read of the standard input waits for as long as nobody types. It holds up no file call, loses
/// no line where two tasks read, and keeps no program from ending.
/// </summary>
[Collection("console")]
public class StandardInputTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>Builds <paramref name="program"/> and starts it with its standard input open and
    /// empty.</summary>
    private static Process Start(string program)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", program));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix);
        return Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
    }

    /// <summary>The next line the program says on its standard error, which it writes at once, or a
    /// failure where none comes in time: the program then waits for something it should not.</summary>
    private static string Marker(Process program)
    {
        var line = program.StandardError.ReadLineAsync();
        if (line.Wait(Patience)) return line.Result ?? "(the output ended)";
        program.Kill(entireProcessTree: true);
        Assert.Fail("the program printed nothing for a minute");
        return "";
    }

    /// <summary>Closes the input and returns what the program printed from here on.</summary>
    private static string[] Finish(Process program)
    {
        program.StandardInput.Close();
        var rest = program.StandardOutput.ReadToEndAsync();
        var errors = program.StandardError.ReadToEndAsync();
        if (!program.WaitForExit(Patience))
        {
            program.Kill(entireProcessTree: true);
            Assert.Fail("the program did not end after its input was closed");
        }
        Assert.True(program.ExitCode == 0, $"exit {program.ExitCode}: {errors.Result}");
        return rest.Result.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void A_task_waiting_for_input_holds_up_no_file_call()
    {
        using var program = Start("""
            import std.io { println, eprintln, stdin };
            import std.task { spawn, sleep, Cancelled };
            import std.time { Duration };
            import std.fs;

            fn main(): void throws [Error, Cancelled] {
                let reader = spawn(() => { let line = try stdin().readLine(); println(f"read {line ?? "nothing"}"); });
                try sleep(Duration.ofMillis(200));
                // more calls than the pool has threads, one after the other and side by side
                for (i in 0..12) {
                    let _ = fs.exists("lyric.toml");
                }
                let beside = [spawn(() => fs.exists("a")), spawn(() => fs.exists("b")), spawn(() => fs.exists("c")),
                    spawn(() => fs.exists("d")), spawn(() => fs.exists("e")), spawn(() => fs.exists("f"))];
                for (t in beside) {
                    let _ = try t.await();
                }
                eprintln("the files are done");
                try reader.await();
            }
            """);

        Assert.Equal("the files are done", Marker(program));
        program.StandardInput.Write("typed\n");
        Assert.Equal(["read typed"], Finish(program));
    }

    [Fact]
    public void Two_tasks_that_read_at_once_get_every_line_once()
    {
        // each task keeps what it read and main prints it at the end: println from two tasks may put
        // one's text into the middle of the other's line
        using var program = Start("""
            import std.collections { List };
            import std.io { println, stdin };
            import std.task { spawn, Cancelled };

            fn reads(name: string): List<string> throws [Error, Cancelled] {
                let got = List<string>.new();
                while (let line = try stdin().readLine()) {
                    got.push(f"{name} {line}");
                }
                return got;
            }

            fn main(): void throws [Error, Cancelled] {
                let a = spawn(() => try reads("a"));
                let b = spawn(() => try reads("b"));
                for (line in try a.await()) {
                    println(line);
                }
                for (line in try b.await()) {
                    println(line);
                }
            }
            """);

        var sent = Enumerable.Range(0, 3000).Select(i => $"line {i:0000} " + new string('x', i % 90)).ToList();
        var output = program.StandardOutput.ReadToEndAsync();
        for (var i = 0; i < sent.Count; i++)
        {
            program.StandardInput.Write(sent[i] + "\n");
            // in bursts, so that a read ends in the middle of a line now and then
            if (i % 50 == 0) { program.StandardInput.Flush(); Thread.Sleep(2); }
        }
        program.StandardInput.Close();
        Assert.True(output.Wait(Patience), "the output did not end");
        Assert.True(program.WaitForExit(Patience));

        var got = output.Result.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(sent, got.Select(line => line[2..]).Order(StringComparer.Ordinal));
        // each task gets its own lines in the order they were sent
        foreach (var name in new[] { "a ", "b " })
        {
            var mine = got.Where(line => line.StartsWith(name, StringComparison.Ordinal)).Select(line => line[2..]).ToList();
            Assert.Equal(mine.Order(StringComparer.Ordinal), mine);
        }
    }

    [Fact]
    public void A_cancelled_task_reads_its_line_and_stops_at_its_next_wait()
    {
        using var program = Start("""
            import std.io { println, eprintln, stdin };
            import std.task { spawn, sleep, Cancelled, TaskStatus };
            import std.time { Duration };

            fn main(): void throws [Error, Cancelled] {
                let reader = spawn(() => {
                    let line = try stdin().readLine();
                    println(f"read {line ?? "nothing"}");
                    try sleep(Duration.ofMillis(1));
                    println("not cancelled");
                });
                try sleep(Duration.ofMillis(200));
                reader.cancel();
                eprintln("cancelled");
                try {
                    try reader.await();
                } catch (_: Cancelled) {
                    println("stopped");
                }
            }
            """);

        Assert.Equal("cancelled", Marker(program));
        program.StandardInput.Write("typed\n");
        Assert.Equal(["read typed", "stopped"], Finish(program));
    }

    [Fact]
    public void A_program_ends_while_a_task_still_reads()
    {
        using var program = Start("""
            import std.io { println, eprintln, stdin };
            import std.task { spawn, sleep, Cancelled };
            import std.time { Duration };

            fn main(): void throws [Error, Cancelled] {
                let _ = spawn(() => { let _ = try stdin().readLine(); });
                try sleep(Duration.ofMillis(200));
                eprintln("done");
            }
            """);

        Assert.Equal("done", Marker(program));
        Assert.True(program.WaitForExit(Patience), "the program waits for its input");
        Assert.Equal(0, program.ExitCode);
    }

    [Fact]
    public void A_program_without_tasks_reads_on_its_own_thread()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println, stdin };

            fn main(): void throws Error {
                while (let line = try stdin().readLine()) {
                    println(line);
                }
            }
            """));
        Assert.Equal(0, Run("build", "-C", dir).Exit);

        var units = Directory.GetFiles(Path.Combine(dir, "out", "cache", "units"), "*.c").Select(File.ReadAllText).ToList();
        Assert.NotEmpty(units);
        Assert.All(units, unit =>
        {
            Assert.DoesNotContain("std_thread_Pool", unit);
            Assert.DoesNotContain("std_thread_CallQueue", unit);
        });
    }
}
