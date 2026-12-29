using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyr/simd.h</c>: the vector operations against a scalar reference, and the panics of the
/// checked ones (<c>runtime/tests/simd.c</c> says which argument ends how).
/// </summary>
public sealed class SimdRuntimeTests
{
    public static TheoryData<Profile> Profiles => [Profile.Debug, Profile.Release];

    public static TheoryData<string, string> Panics => new()
    {
        { "add", "panic [LYR-RT0002]: arithmetic overflow in '+'" },
        { "sub", "panic [LYR-RT0002]: arithmetic overflow in '-'" },
        { "mul", "panic [LYR-RT0002]: arithmetic overflow in '*'" },
        { "mul64", "panic [LYR-RT0002]: arithmetic overflow in '*'" },
        { "sum", "panic [LYR-RT0002]: arithmetic overflow in '+'" },
        { "product", "panic [LYR-RT0002]: arithmetic overflow in '*'" },
        { "div0", "panic [LYR-RT0001]: division by zero" },
        { "divmin", "panic [LYR-RT0002]: arithmetic overflow in '/'" },
        { "load", "panic [LYR-RT0003]" },
        { "store", "panic [LYR-RT0003]" },
        { "partial", "panic [LYR-RT0003]" },
        { "storepartial", "panic [LYR-RT0003]" },
        { "shuffle", "panic [LYR-RT0003]: index 4 out of bounds for length 4" },
        { "shift", "panic [LYR-RT0002]: shift by 16 exceeds the width of 16 bits" },
        { "shifts", "panic [LYR-RT0002]: shift by -1 exceeds the width of 32 bits" },
    };

    [Theory]
    [MemberData(nameof(Profiles))]
    public void The_vector_operations_agree_with_the_scalar_ones(Profile profile)
    {
        var result = RuntimeBuildTests.RunTest("simd", profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("simd ok", result.Stdout.Trim());
    }

    [Theory]
    [MemberData(nameof(Panics))]
    public void A_checked_vector_operation_panics_with_its_code(string which, string firstLine)
    {
        var result = RuntimeBuildTests.RunTest("simd", Profile.Debug, args: [which]);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.StartsWith(firstLine, result.Stderr.ReplaceLineEndings("\n").Split('\n')[0]);
    }
}
