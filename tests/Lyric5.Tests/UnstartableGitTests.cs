using static Lyric5.Tests.PackageFixture;
using static Lyric5.Tests.ToolchainFixture;

namespace Lyric5.Tests;

/// <summary>The tests that change the process's PATH: alone, so that no other test looks a program
/// up in it meanwhile.</summary>
[CollectionDefinition(nameof(ChangedPath), DisableParallelization = true)]
public sealed class ChangedPath;

/// <summary>A git that is found and cannot be started: said where git was needed, and passed over
/// where it was only asked for.</summary>
[Collection(nameof(ChangedPath))]
public class UnstartableGitTests
{
    /// <summary>A directory whose git cannot be run, in front of the PATH: no program on Windows,
    /// and elsewhere one the system refuses the format of.</summary>
    private static IDisposable UnrunnableGit()
    {
        var bin = TestDirectories.Fresh("lyric5-git-");
        var file = Path.Combine(bin, OperatingSystem.IsWindows() ? "git.exe" : "git");
        File.WriteAllText(file, "not a program\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return Variable("PATH", bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
    }

    [Fact]
    public void A_dependency_from_git_is_refused_at_its_line()
    {
        var root = TestDirectories.Fresh("lyric5-git-app-");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "lyric.toml"),
            "[package]\nname = \"app\"\nversion = \"0.1.0\"\n\n[dependencies]\ngeo = { git = \"https://lyric.invalid/geo\", tag = \"v1.0.0\" }\n");
        File.WriteAllText(Path.Combine(root, "src", "main.lyr"), "fn main(): void {}\n");
        using var cache = Variable("LYRIC_CACHE", TestDirectories.Fresh("lyric5-git-cache-"));
        using var path = UnrunnableGit();
        var (exit, _, error) = RunRaw("check", "-C", root);
        Assert.Equal(2, exit);
        Assert.Contains("error[LYR-PKG0007]: 'geo' is read from git, and 'git' could not be started: ", error);
        Assert.Contains("lyric.toml:6:1", error);
    }

    [Fact]
    public void A_new_package_does_without_git_unless_the_flag_insists()
    {
        var root = TestDirectories.Fresh("lyric5-git-new-");
        using var asked = Variable("LYRIC_GIT_ON_NEW", "1");
        using var path = UnrunnableGit();
        var (exit, output, error) = RunRaw("new", "asked", "-C", root);
        Assert.True(exit == 0, error);
        Assert.Contains("created program package 'asked'", output);
        var (flagged, _, why) = RunRaw("new", "flagged", "-C", root, "--git");
        Assert.Equal(2, flagged);
        Assert.Contains("--git asks for a repository, and 'git' could not be started: ", why);
    }
}
