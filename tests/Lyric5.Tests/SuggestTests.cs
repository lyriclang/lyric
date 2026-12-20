using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>A mistyped verb, option or toolchain action is answered with the nearest one that
/// exists — and with nothing where none is near.</summary>
[Collection("console")]
public class SuggestTests
{
    [Theory]
    [InlineData("bild", "build")]
    [InlineData("buidl", "build")]
    [InlineData("chek", "check")]
    [InlineData("metdata", "metadata")]
    public void An_unknown_verb_names_the_nearest(string typed, string meant)
    {
        var (exit, _, error) = RunRaw(typed);
        Assert.Equal(2, exit);
        Assert.Contains($"error[LYR-CLI0003]: unknown verb '{typed}'; did you mean '{meant}'?", error);
    }

    [Theory]
    [InlineData("xyzzy")]
    [InlineData("q")]
    public void An_unknown_verb_nothing_is_near_says_no_guess(string typed)
    {
        var (exit, _, error) = RunRaw(typed);
        Assert.Equal(2, exit);
        Assert.Contains($"unknown verb '{typed}'\n", error);
        Assert.DoesNotContain("did you mean", error);
    }

    [Theory]
    [InlineData("--profil=x", "--profile")]
    [InlineData("--no-lt", "--no-lto")]
    [InlineData("--lockd", "--locked")]
    [InlineData("--taregt", "--target")]
    public void An_unknown_option_names_the_nearest(string typed, string meant)
    {
        var (exit, _, error) = RunRaw("build", typed);
        Assert.Equal(2, exit);
        Assert.Contains($"unknown option '{typed}' for 'build'; did you mean '{meant}'?", error);
    }

    [Fact]
    public void An_unknown_option_nothing_is_near_says_no_guess()
    {
        var (_, _, error) = RunRaw("build", "--zzzzzz");
        Assert.Contains("unknown option '--zzzzzz' for 'build'\n", error);
    }

    [Fact]
    public void An_unknown_toolchain_action_names_the_nearest()
    {
        var (exit, _, error) = RunRaw("toolchain", "remov");
        Assert.Equal(2, exit);
        Assert.Contains("no action 'remov' for 'toolchain'; did you mean 'remove'?", error);
        Assert.Contains("no action 'zzz' for 'toolchain': install, list, default, remove or update", RunRaw("toolchain", "zzz").Err);
    }
}
