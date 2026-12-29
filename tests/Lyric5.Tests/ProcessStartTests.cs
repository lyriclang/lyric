using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;
using static Lyric5.Tests.ToolchainFixture;

namespace Lyric5.Tests;

/// <summary>A child process that does not start is the system's answer — said with its reason, and
/// never as a fault of the toolchain.</summary>
[Collection("console")]
public class ProcessStartTests
{
    /// <summary>A file that is there and cannot be run: no program on Windows, no right to run it
    /// elsewhere.</summary>
    private static string Unrunnable()
    {
        var file = Path.Combine(TestDirectories.Fresh("lyric5-start-"), OperatingSystem.IsWindows() ? "zig.exe" : "zig");
        File.WriteAllText(file, "not a program\n");
        return file;
    }

    [Fact]
    public void A_run_that_does_not_start_names_the_file_and_the_reason()
    {
        var file = Unrunnable();
        var failure = Assert.Throws<ProcessStartException>(() => ProcessRunner.Run(file, ["version"], TimeSpan.FromSeconds(10)));
        Assert.StartsWith($"'{file}' could not be started: ", failure.Message);
        Assert.NotEqual(0, failure.NativeErrorCode);
        Assert.Null(ProcessRunner.TryRun(file, ["version"], TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void A_compiler_that_did_not_start_is_not_one_and_is_asked_again()
    {
        var file = Unrunnable();
        var home = TestDirectories.Fresh("lyric5-start-");
        for (var asked = 0; asked < 2; asked++) // no empty answer was remembered
        {
            Assert.Null(CCompiler.Locate(file, home, out var why));
            Assert.StartsWith($"'{file}' could not be started: ", why?.Message);
        }
    }

    [Fact]
    public void An_installed_zig_that_cannot_be_started_leaves_the_search_to_the_PATH()
    {
        var home = TestDirectories.Fresh("lyric5-start-");
        var onPath = CCompiler.Locate(null, home);
        Assert.NotNull(onPath);
        var binary = LyricHome.ZigBinary(home, LyricHome.ZigVersion);
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        File.WriteAllText(binary, "not a program\n");
        Assert.Equal(onPath.Path, CCompiler.Locate(null, home, out var why)?.Path);
        Assert.StartsWith($"'{binary}' could not be started: ", why?.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(12)] // from this many units on they compile side by side
    public void A_compile_that_does_not_start_is_a_build_failure(int count)
    {
        var dir = TestDirectories.Fresh("lyric5-start-");
        var units = Enumerable.Range(0, count).Select(i =>
        {
            var source = Path.Combine(dir, $"u{i}.c");
            File.WriteAllText(source, $"int u{i};\n");
            return new CUnit(source, [], [], false);
        }).ToList();
        var missing = new CCompiler(CCompilerKind.Zig, Path.Combine(dir, "gone", "zig"), "0.0.0");
        var build = new CBuild(missing, Target.Host, Profile.Debug, Path.Combine(dir, "cache"));
        var failure = Assert.Throws<CBuildException>(() => build.Compile(units));
        Assert.Contains("could not be started: ", failure.Message);
        Assert.Contains("'-j'", failure.Message);
    }

    [Fact]
    public void What_needs_no_compiler_goes_on_and_names_the_one_that_did_not_start()
    {
        var file = Unrunnable();
        using var _ = Variable("LYRIC_CC", file);
        var root = TestDirectories.Fresh("lyric5-start-");
        File.WriteAllText(Path.Combine(root, "hello.lyr"), "fn main(): void {}\n");

        var (checkExit, _, checkError) = RunRaw("check", Path.Combine(root, "hello.lyr"));
        Assert.True(checkExit == 0, checkError);
        var (doctorExit, doctor, _) = RunRaw("doctor");
        Assert.Equal(1, doctorExit);
        Assert.Contains($"'{file}' could not be started: ", doctor);
        Assert.Matches(@"(?m)^  ok       ", doctor); // the other checks are still made
        foreach (var verb in new[] { "env", "version" })
        {
            var (exit, output, error) = RunRaw(verb);
            Assert.True(exit == 0, error);
            Assert.Contains($"'{file}' could not be started: ", output);
        }
    }

    [Fact]
    public void A_command_says_it_as_a_build_message_and_not_as_an_internal_error()
    {
        var file = Unrunnable();
        using var _ = Variable("LYRIC_CC", file);
        var root = TestDirectories.Fresh("lyric5-start-");
        File.WriteAllText(Path.Combine(root, "hello.lyr"), "fn main(): void {}\n");
        var (exit, _, error) = RunRaw("build", Path.Combine(root, "hello.lyr"));
        Assert.Equal(2, exit);
        Assert.Contains("error[LYR-BLD0001]: '" + file + "' could not be started: ", error);
        Assert.DoesNotContain("ICE0001", error);
    }
}
