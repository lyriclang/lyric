using Lyric5.Toolchain;

namespace Lyric5.Tests;

/// <summary>
/// <c>lyr/simd.h</c>: the vector operations against a scalar reference, and the panics of the
/// checked ones (<c>runtime/tests/simd.c</c> says which argument ends how).
/// </summary>
public sealed class SimdRuntimeTests
{
    /// <summary>Every profile with every part of the comparisons: one element type, then what
    /// is left (<c>SIMD_PART</c> in <c>simd.c</c>). The whole in one C build ran past the build's
    /// time limit on a busy machine.</summary>
    public static TheoryData<Profile, int> Parts()
    {
        var data = new TheoryData<Profile, int>();
        foreach (var profile in new[] { Profile.Debug, Profile.Release })
            for (var part = 1; part <= 11; part++)
                data.Add(profile, part);
        return data;
    }

    private static ProcessRunner.Result RunPart(Profile profile, int part, string[]? args = null) =>
        RuntimeBuildTests.RunTest("simd", profile, args: args, binary: $"simd-{part}", defines: [$"SIMD_PART={part}"]);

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
    [MemberData(nameof(Parts))]
    public void The_vector_operations_agree_with_the_scalar_ones(Profile profile, int part)
    {
        var result = RunPart(profile, part);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.Equal("simd ok", result.Stdout.Trim());
    }

    [Theory]
    [MemberData(nameof(Panics))]
    public void A_checked_vector_operation_panics_with_its_code(string which, string firstLine)
    {
        var result = RunPart(Profile.Debug, 0, [which]);
        Assert.True(result.ExitCode == 101, $"exit {result.ExitCode}\nstderr:\n{result.Stderr}");
        Assert.StartsWith(firstLine, result.Stderr.ReplaceLineEndings("\n").Split('\n')[0]);
    }
}
