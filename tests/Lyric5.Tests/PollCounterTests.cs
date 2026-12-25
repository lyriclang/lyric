using System.Diagnostics;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// The two polls share one counter of the function: a loop's head counts down one pass at a time
/// (<c>LYR_LOOP_POLL</c>), a strip-mined loop's block counts down its passes at once
/// (<c>LYR_POLL_BLOCK</c>). Whatever mix of the two a function runs, a stop waits at most
/// <c>LYR_POLL_EVERY</c> passes, and the counter is never left at 0 where the next head would take it
/// round the unsigned range and not poll for 2^32 passes. The macros run in C over mixed sequences.
/// </summary>
public class PollCounterTests
{
    private const string Program = """
        #include "lyr/lyr.h"
        #include <stdio.h>
        #include <stdint.h>

        int lyr_gc_stop_requested = 1;
        static uint64_t since = 0, longest = 0, checks = 0;
        void lyr_gc_safepoint_slow(void) { since = 0; checks++; }

        static uint32_t state = 12345u;
        static uint32_t next(void) { state = state * 1664525u + 1013904223u; return state >> 8; }

        int main(void) {
            uint32_t poll = LYR_POLL_EVERY;
            static const uint32_t sizes[] = {1, 8, 1023, 1024, 7, 500, 1000, 3};
            for (uint64_t op = 0; op < 5000000; op++) {
                uint32_t r = next();
                if (r % 3 == 0) {
                    uint32_t n = sizes[(r >> 4) % 8];
                    LYR_POLL_BLOCK(poll, n);
                    since += n;
                } else {
                    LYR_LOOP_POLL(poll);
                    since += 1;
                }
                if (since > longest) longest = since;
            }
            printf("%llu %llu\n", (unsigned long long)longest, (unsigned long long)checks);
            return longest <= LYR_POLL_EVERY ? 0 : 1;
        }
        """;

    [Fact]
    public void A_stop_waits_at_most_a_block_whatever_mix_of_loops_and_blocks_runs()
    {
        // the stub says a stop is requested, so every poll that reaches the flag counts as a check
        var root = RuntimeLayout.FindRoot(AppContext.BaseDirectory);
        var dir = Directory.CreateTempSubdirectory("lyr-poll-").FullName;
        try
        {
            var source = Path.Combine(dir, "poll.c");
            File.WriteAllText(source, Program);
            var compiler = CCompiler.Locate() ?? throw new InvalidOperationException("no C compiler");
            var exe = Path.Combine(dir, "poll" + Target.Host.ExecutableSuffix);
            var start = new ProcessStartInfo(compiler.Path) { RedirectStandardError = true, RedirectStandardOutput = true };
            if (compiler.Kind == CCompilerKind.Zig) start.ArgumentList.Add("cc");
            foreach (var arg in new[] { "-std=c11", "-O1", "-I", RuntimeLayout.IncludeDir(root), source, "-o", exe })
                start.ArgumentList.Add(arg);
            using (var build = Process.Start(start)!)
            {
                var error = build.StandardError.ReadToEndAsync();
                build.StandardOutput.ReadToEnd();
                build.WaitForExit();
                Assert.True(build.ExitCode == 0, error.Result);
            }
            var ran = ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
            Assert.True(ran.ExitCode == 0, $"the longest stretch between two checks, in passes, and the checks: {ran.Stdout}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
