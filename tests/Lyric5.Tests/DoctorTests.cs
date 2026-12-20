using Lyric5.Build;
using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;
using static Lyric5.Tests.ToolchainFixture;

namespace Lyric5.Tests;

/// <summary><c>lyric doctor</c>: it looks at what a build needs and says what is wrong, exit 1
/// where anything is.</summary>
[Collection("console")]
public class DoctorTests
{
    private static ToolchainHome HomeWith(string defaultVersion, params string[] installed)
    {
        var home = new ToolchainHome(TestDirectories.Fresh("lyric-doctor-"));
        foreach (var version in installed)
        {
            Directory.CreateDirectory(home.DirectoryOf(version));
            File.WriteAllText(Path.Combine(home.DirectoryOf(version), ToolchainManifest.FileName), "{}");
        }
        File.WriteAllText(home.Config, $"default = \"{defaultVersion}\"\n");
        return home;
    }

    [Fact]
    public void A_compiler_that_is_not_there_is_a_problem_and_the_exit_is_1()
    {
        var home = HomeWith("9.0.0", "9.0.0");
        using var _ = Variable("LYRIC_HOME", home.Root);
        using var __ = Variable("LYRIC_CC", Path.Combine(home.Root, "no-such-compiler"));
        var (exit, output, _) = RunRaw("doctor");
        Assert.Equal(1, exit);
        Assert.Matches(@"(?m)^  problem  compiler +LYRIC_CC names .*no-such-compiler.*, and it is not a compiler found$", output);
        Assert.Contains("= help: lyric toolchain install zig", output);
        Assert.Matches(@"(?m)^\d+ problems? found$", output); // the home's bin is not on this machine's PATH either
        // what is right is said as right, in the same run
        Assert.Matches(@"(?m)^  ok       default +lyric 9\.0\.0$", output);
        Assert.Matches(@"(?m)^  ok       servers +no process of another toolchain runs$", output);
    }

    [Fact]
    public void A_default_that_is_not_installed_and_a_cache_that_cannot_be_written_are_problems()
    {
        var home = HomeWith("9.0.0", "8.0.0");
        var notADirectory = Path.Combine(home.Root, "a-file");
        File.WriteAllText(notADirectory, "");
        using var _ = Variable("LYRIC_HOME", home.Root);
        using var __ = Variable("LYRIC_CACHE", Path.Combine(notADirectory, "cache"));
        var (exit, output, _) = RunRaw("doctor");
        Assert.Equal(1, exit);
        Assert.Matches(@"(?m)^  problem  default +config\.toml names lyric 9\.0\.0, which is not installed$", output);
        // a path under a file is no directory: not made yet, so not a problem of its own — the
        // directory the cache is made in is
        Assert.DoesNotContain("problem  home", output);
    }

    [Fact]
    public void A_process_of_another_toolchain_is_a_note_with_its_number()
    {
        var program = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "ping.exe")
            : OperatingSystem.IsLinux() ? "/bin/sh" : null;
        if (program is null || !File.Exists(program)) return; // macOS: a system binary copied is not run
        var home = HomeWith("9.0.0", "9.0.0", "8.0.0");
        var copy = Path.Combine(home.DirectoryOf("8.0.0"), "lyric" + Target.Host.ExecutableSuffix);
        File.Copy(program, copy);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // what this machine finds wrong on its own (another zig, a PATH without the home's bin) is the baseline:
        // the other toolchain's process must change neither the exit code nor the count of problems
        string Count(string text) => System.Text.RegularExpressions.Regex.Match(text, @"(?m)^(no|\d+) problems? found$").Value;
        int baselineExit; string baseline;
        using (Variable("LYRIC_HOME", home.Root)) { var b = RunRaw("doctor"); baselineExit = b.Exit; baseline = Count(b.Out); }
        var start = new System.Diagnostics.ProcessStartInfo(copy) { WorkingDirectory = Path.GetTempPath(), CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true };
        if (OperatingSystem.IsWindows()) { start.ArgumentList.Add("-n"); start.ArgumentList.Add("60"); start.ArgumentList.Add("127.0.0.1"); }
        else { start.ArgumentList.Add("-c"); start.ArgumentList.Add("read line"); } // a shell blocks on its open stdin; a copied multi-call sleep would not run under another name
        using var running = System.Diagnostics.Process.Start(start)!;
        try
        {
            using var _ = Variable("LYRIC_HOME", home.Root);
            Thread.Sleep(300);
            Assert.False(running.HasExited, "the copy ended at once, exit code " + (running.HasExited ? running.ExitCode : 0));
            var (exit, output, _) = RunRaw("doctor");
            Assert.True(exit == baselineExit && Count(output) == baseline, $"baseline {baselineExit} {baseline}:\n{output}");
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(output, $@"(?m)^  note     servers +lyric 8\.0\.0 \(pid {running.Id}\) still runs; the default is lyric 9\.0\.0\r?$"), $"copy {copy}, pid {running.Id}, home {home.Root}:\n{output}");
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }
    }

    [Fact]
    public void Doctor_takes_no_words_and_is_in_the_help()
    {
        Assert.Equal(2, RunRaw("doctor", "now").Exit);
        Assert.Contains("\n  doctor ", RunRaw("help").Out);
    }
}
