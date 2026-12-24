using Lyric5.Build;
using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// The tool that folds <c>changelog.d/</c> into <c>CHANGELOG.md</c>
/// (<c>tooling/changelog/test_changelog.py</c>, in Python as the tool is).
/// </summary>
public class ChangelogToolTests
{
    private static readonly string Tooling = Path.Combine(RuntimeLayout.FindRoot(AppContext.BaseDirectory), "tooling", "changelog");

    [Fact]
    public void Entries_merge_in_order_and_what_cannot_merge_is_refused()
    {
        if (OperatingSystem.IsWindows()) return; // the same code on every system, run on the others
        var ran = ProcessRunner.Run("python3", ["-I", Path.Combine(Tooling, "test_changelog.py")], TimeSpan.FromMinutes(2));
        Assert.True(ran.ExitCode == 0, ran.Stdout + ran.Stderr);
        Assert.Contains("failures: 0", ran.Stdout);
    }
}
