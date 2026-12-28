using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Lyric5.Compiler;
using Profile = Lyric5.Toolchain.Profile;

namespace Lyric5.Tests;

/// <summary>
/// The built-in floating-point operations of <c>std.math</c>, at both widths, compared by their
/// bits: in the binary and at <c>comptime</c>, against expectations this class computes itself —
/// <c>fma</c> against exact integer arithmetic. Each operation reaches the C as a builtin and no
/// longer as a call of a C symbol.
/// </summary>
public class FloatOperationTests
{
    private static readonly double[] Doubles =
    [
        0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity,
        Wide(0x7FF8_0000_0000_0000), Wide(0xFFF8_0000_0000_0123),
        double.Epsilon, -double.Epsilon, Wide(0x000F_FFFF_FFFF_FFFF),
        0.5, -0.5, 1.5, -1.5, 2.5, -2.5, 0.49999999999999994, 2251799813685248.5,
        1.0, -1.0, 2.0, double.MaxValue, double.MinValue,
    ];

    private static readonly float[] Singles =
    [
        0f, -0f, float.PositiveInfinity, float.NegativeInfinity,
        Narrow(0x7FC0_0000), Narrow(0xFFC0_0123),
        float.Epsilon, -float.Epsilon, Narrow(0x007F_FFFF),
        0.5f, -0.5f, 1.5f, -1.5f, 2.5f, -2.5f, Narrow(0x3EFF_FFFF), 4194304.5f,
        1f, -1f, 2f, float.MaxValue, float.MinValue,
    ];

    private static double Wide(ulong bits) => BitConverter.UInt64BitsToDouble(bits);
    private static float Narrow(uint bits) => BitConverter.UInt32BitsToSingle(bits);
    private static ulong Bits(double x) => BitConverter.DoubleToUInt64Bits(x);
    private static ulong Bits(float x) => BitConverter.SingleToUInt32Bits(x);

    private const ulong QuietWide = 0x7FF8_0000_0000_0000;
    private const ulong QuietNarrow = 0x7FC0_0000;

    /// <summary>One argument list and the bits it has to give.</summary>
    private sealed record Case(bool Single, ulong[] Arguments, ulong Expected);

    [Theory]
    [InlineData("min", Profile.Debug)]
    [InlineData("min", Profile.Release)]
    [InlineData("max", Profile.Debug)]
    [InlineData("max", Profile.Release)]
    [InlineData("fma", Profile.Debug)]
    [InlineData("fma", Profile.Release)]
    [InlineData("sqrt", Profile.Debug)]
    [InlineData("sqrt", Profile.Release)]
    [InlineData("abs", Profile.Debug)]
    [InlineData("abs", Profile.Release)]
    [InlineData("floor", Profile.Debug)]
    [InlineData("floor", Profile.Release)]
    [InlineData("ceil", Profile.Debug)]
    [InlineData("ceil", Profile.Release)]
    [InlineData("round", Profile.Debug)]
    [InlineData("round", Profile.Release)]
    [InlineData("trunc", Profile.Debug)]
    [InlineData("trunc", Profile.Release)]
    public void An_operation_is_built_in_and_gives_the_expected_bits(string function, Profile profile)
    {
        var cases = CasesOf(function);
        var units = Emit(Program(function, cases));
        var c = string.Concat(units.Select(u => u.Text));
        Assert.Contains($"LYR_FLOAT_{function.ToUpperInvariant()}(", c);
        Assert.DoesNotContain($"LYR_C_SYMBOL(\"{function}\")", c);

        var result = RuntimeBuildTests.RunEmitted(units, "float-" + function, profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\n{result.Stderr}");
        var lines = result.Stdout.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        Assert.Equal(cases.Count, lines.Length);

        var wrong = new List<string>();
        for (var i = 0; i < cases.Count; i++)
        {
            // "<in the binary> <at compile time>"
            var expected = $"{cases[i].Expected} {cases[i].Expected}";
            if (lines[i] != expected)
                wrong.Add($"{(cases[i].Single ? "float32" : "float")} {function}({string.Join(", ", cases[i].Arguments.Select(a => $"0x{a:X}"))}): "
                          + $"got {lines[i]}, expected {expected}");
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cases.Count} differ\n{string.Join('\n', wrong.Take(20))}");
    }

    /// <summary>The iterators' <c>min</c> and <c>max</c> follow the free functions: NaN wins
    /// wherever it stands, and the zeros are ordered by their sign.</summary>
    [Theory]
    [InlineData(Profile.Debug)]
    [InlineData(Profile.Release)]
    public void An_iterators_extremes_do_not_depend_on_the_order(Profile profile)
    {
        var units = Emit("""
            import std.io { println };

            fn extremes(): uint64[] {
                let n = float.nan;
                let m: float32 = float32.nan;
                let one: float32 = 1.0;
                let zero: float32 = 0.0;
                return [
                    ([1.0, n, 3.0].iter().min() ?? 0.0).toBits(),
                    ([1.0, n, 3.0].iter().max() ?? 0.0).toBits(),
                    ([n, 1.0].iter().min() ?? 0.0).toBits(),
                    ([1.0, n].iter().max() ?? 0.0).toBits(),
                    ([0.0, -0.0].iter().min() ?? 1.0).toBits(),
                    ([-0.0, 0.0].iter().min() ?? 1.0).toBits(),
                    ([0.0, -0.0].iter().max() ?? 1.0).toBits(),
                    ([-0.0, 0.0].iter().max() ?? 1.0).toBits(),
                    ([one, m].iter().min() ?? zero).toBits(),
                    ([m, one].iter().max() ?? zero).toBits(),
                    ([zero, -zero].iter().min() ?? one).toBits(),
                    ([-zero, zero].iter().max() ?? one).toBits(),
                ];
            }

            fn main(): void {
                let at = comptime extremes();
                let run = extremes();
                for (i in 0..run.length()) {
                    println(f"{run[i]} {at[i]}");
                }
            }
            """);
        var result = RuntimeBuildTests.RunEmitted(units, "float-extremes", profile);
        Assert.True(result.ExitCode == 0, $"exit {result.ExitCode}\n{result.Stderr}");
        ulong negative = Bits(-0.0), negativeNarrow = Bits(-0f);
        ulong[] expected =
        [
            QuietWide, QuietWide, QuietWide, QuietWide, negative, negative, 0, 0,
            QuietNarrow, QuietNarrow, negativeNarrow, 0,
        ];
        Assert.Equal(string.Concat(expected.Select(e => $"{e} {e}\n")), result.Stdout.Replace("\r\n", "\n"));
    }

    /// <summary>A type that is no floating-point type keeps the comparison it has, and pays
    /// nothing for the float rule.</summary>
    [Fact]
    public void Another_ordered_type_is_compared_as_before()
    {
        var c = string.Concat(Emit("""
            import std.io { println };
            import std.math { min, max, abs };

            fn main(): void {
                println(f"{min(3, 7)} {max("a", "b")} {abs(-3)} {[3, 1].iter().min() ?? 0}");
            }
            """).Select(u => u.Text));
        Assert.DoesNotContain("LYR_FLOAT_MIN(", c);
        Assert.DoesNotContain("LYR_FLOAT_MAX(", c);
        Assert.DoesNotContain("LYR_FLOAT_ABS(", c);

        // the same calls at a float do reach the rule, so the absence above means something
        var floating = string.Concat(Emit("""
            import std.io { println };
            import std.math { min };

            fn main(): void {
                println(f"{min(3.0, 7.0)}");
            }
            """).Select(u => u.Text));
        Assert.Contains("LYR_FLOAT_MIN(", floating);
    }

    private static IReadOnlyList<CEmitter.Unit> Emit(string text)
    {
        var result = TestCompiler.Lower("programs/float_operations.lyr", text);
        var rendered = new StringWriter();
        result.Diagnostics.RenderText(rendered);
        Assert.True(result.Ok && result.Ir is not null, rendered.ToString());
        Assert.True(SubsetGate.Check(result.Ir!, result.Diagnostics), rendered.ToString());
        return CEmitter.Emit(result.Ir!, result.Sources, TestCompiler.Stdlib).ToList();
    }

    /// <summary>A program that prints, per case, the bits computed at run time and those
    /// computed at compile time. <c>z</c> is zero at both, and at run time the C compiler cannot
    /// know it, so it folds no case away.</summary>
    private static string Program(string function, IReadOnlyList<Case> cases)
    {
        var text = new StringBuilder($"import std.io {{ println }};\nimport std.math {{ {function} }};\nimport std.os {{ args }};\n\n");
        text.Append("fn results(z: uint64): uint64[] {\n    return [\n");
        foreach (var one in cases)
        {
            var type = one.Single ? "float32" : "float";
            var arguments = string.Join(", ", one.Arguments.Select(a => $"{type}.fromBits(0x{a:X} ^ z)"));
            text.Append($"        {function}({arguments}).toBits(),\n");
        }

        text.Append("""
                ];
            }

            fn main(): void {
                let at = comptime results(0);
                let run = results((args().length() - 1) as uint64);
                for (i in 0..run.length()) {
                    println(f"{run[i]} {at[i]}");
                }
            }
            """);
        return text.ToString();
    }

    private static List<Case> CasesOf(string function)
    {
        var cases = new List<Case>();
        switch (function)
        {
            case "min" or "max":
                var least = function == "min";
                foreach (var a in Doubles)
                foreach (var b in Doubles)
                    cases.Add(new(false, [Bits(a), Bits(b)],
                        double.IsNaN(a) || double.IsNaN(b) ? QuietWide : Bits(least ? Math.Min(a, b) : Math.Max(a, b))));
                foreach (var a in Singles)
                foreach (var b in Singles)
                    cases.Add(new(true, [Bits(a), Bits(b)],
                        float.IsNaN(a) || float.IsNaN(b) ? QuietNarrow : Bits(least ? MathF.Min(a, b) : MathF.Max(a, b))));
                break;

            case "fma":
                foreach (var (a, b, c) in FusedCases())
                    cases.Add(new(false, [Bits(a), Bits(b), Bits(c)], Fused(a, b, c, single: false)));
                foreach (var (a, b, c) in FusedSingleCases())
                    cases.Add(new(true, [Bits(a), Bits(b), Bits(c)], Fused(a, b, c, single: true)));
                break;

            default:
                foreach (var x in Doubles)
                    cases.Add(new(false, [Bits(x)], Unary(function, x, single: false)));
                foreach (var x in Singles)
                    cases.Add(new(true, [Bits(x)], Unary(function, x, single: true)));
                break;
        }

        return cases;
    }

    private static ulong Unary(string function, double x, bool single)
    {
        ulong Of(double v) => single ? Bits((float)v) : Bits(v);
        // a quiet NaN goes through unchanged, its sign and payload with it
        if (double.IsNaN(x)) return Of(x);
        // the NaN of a root below zero is the processor's own: x86 sets the sign, AArch64 not
        if (function == "sqrt" && x < 0)
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? (single ? QuietNarrow : QuietWide)
                : (single ? 0xFFC0_0000UL : 0xFFF8_0000_0000_0000UL);
        return Of(function switch
        {
            "sqrt" => Math.Sqrt(x),
            "abs" => Math.Abs(x),
            "floor" => Math.Floor(x),
            "ceil" => Math.Ceiling(x),
            "round" => Math.Round(x, MidpointRounding.AwayFromZero),
            "trunc" => Math.Truncate(x),
            _ => throw new ArgumentException(function),
        });
    }

    private static IEnumerable<(double, double, double)> FusedCases()
    {
        yield return (0.1, 10.0, -1.0);                                // the product's rounding is lost twice over
        yield return (double.MaxValue, 2.0, -double.MaxValue);         // the product alone overflows
        yield return (double.MaxValue, 2.0, double.NegativeInfinity);
        yield return (double.Epsilon, 0.5, double.Epsilon);            // subnormal results
        yield return (double.Epsilon, 0.5, 0.0);
        yield return (-double.Epsilon, 0.5, 0.0);
        yield return (Wide(0x0010_0000_0000_0001), 0.5, -double.Epsilon);
        yield return (1.0, 1.0, -1.0);                                 // an exact zero is +0.0
        yield return (0.0, 1.0, -0.0);
        yield return (-0.0, 1.0, -0.0);
        yield return (double.PositiveInfinity, 0.0, 1.0);
        yield return (double.PositiveInfinity, 1.0, double.NegativeInfinity);
        yield return (Wide(0xFFF8_0000_0000_0123), 1.0, 1.0);
        yield return (1.0, 1.0, Wide(0xFFF8_0000_0000_0123));
        yield return (1.0 + Math.ScaleB(1, -52), 1.0 - Math.ScaleB(1, -52), -1.0);
        var random = new Random(20260101);
        for (var i = 0; i < 300; i++)
        {
            // any bits, and then products that nearly cancel the addend: where one rounding and
            // two differ
            double a = Wide((ulong)random.NextInt64(long.MinValue, long.MaxValue)),
                b = Wide((ulong)random.NextInt64(long.MinValue, long.MaxValue)),
                c = Wide((ulong)random.NextInt64(long.MinValue, long.MaxValue));
            if (!double.IsNaN(a) && !double.IsNaN(b) && !double.IsNaN(c)) yield return (a, b, c);
            double x = random.NextDouble() * 8 - 4, y = random.NextDouble() * 8 - 4;
            yield return (x, y, -(x * y));
        }
    }

    private static IEnumerable<(float, float, float)> FusedSingleCases()
    {
        // 1 + 2^-23 + 2^-24 - 2^-70: by way of double it lands on the tie and rounds up, once
        // rounded it lies below the tie
        yield return (Narrow(0x3380_0001), Narrow(0x3F7F_FFFE), Narrow(0x3F80_0001));
        yield return (0.1f, 10f, -1f);
        yield return (float.MaxValue, 2f, -float.MaxValue);
        yield return (float.Epsilon, 0.5f, float.Epsilon);
        yield return (float.Epsilon, 0.5f, 0f);
        yield return (-0f, 1f, -0f);
        yield return (float.PositiveInfinity, 0f, 1f);
        yield return (Narrow(0xFFC0_0123), 1f, 1f);
        var random = new Random(20260102);
        for (var i = 0; i < 300; i++)
        {
            float a = Narrow((uint)random.NextInt64(0, 1L << 32)),
                b = Narrow((uint)random.NextInt64(0, 1L << 32)),
                c = Narrow((uint)random.NextInt64(0, 1L << 32));
            if (!float.IsNaN(a) && !float.IsNaN(b) && !float.IsNaN(c)) yield return (a, b, c);
            float x = random.NextSingle() * 8 - 4, y = random.NextSingle() * 8 - 4;
            yield return (x, y, -(x * y));
        }
    }

    /// <summary><c>a * b + c</c> in integers, rounded once to nearest, ties to even: the oracle.</summary>
    private static ulong Fused(double a, double b, double c, bool single)
    {
        ulong Of(double v) => double.IsNaN(v) ? (single ? QuietNarrow : QuietWide) : single ? Bits((float)v) : Bits(v);
        if (!double.IsFinite(a) || !double.IsFinite(b)) return Of(a * b + c);
        if (!double.IsFinite(c)) return Of(c);

        var (ma, ea, na) = Split(a);
        var (mb, eb, nb) = Split(b);
        var (mc, ec, nc) = Split(c);
        BigInteger product = ma * mb;
        var productExponent = ea + eb;
        var low = Math.Min(productExponent, ec);
        var sum = ((na != nb ? -product : product) << (productExponent - low)) + ((nc ? -mc : mc) << (ec - low));
        if (sum.IsZero) return Of(product.IsZero && mc.IsZero && na != nb && nc ? -0.0 : 0.0);

        var magnitude = BigInteger.Abs(sum);
        var (precision, lowest) = single ? (24, -149) : (53, -1074);
        var unit = Math.Max(low + (int)magnitude.GetBitLength() - precision, lowest);
        var shift = unit - low;
        BigInteger kept;
        if (shift <= 0) kept = magnitude << -shift;
        else
        {
            kept = magnitude >> shift;
            var rest = magnitude - (kept << shift);
            var half = BigInteger.One << (shift - 1);
            if (rest > half || (rest == half && !kept.IsEven)) kept++;
        }

        var rounded = Math.ScaleB((double)kept, unit);
        return Of(sum.Sign < 0 ? -rounded : rounded);
    }

    private static (BigInteger Mantissa, int Exponent, bool Negative) Split(double x)
    {
        var bits = Bits(x);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0x000F_FFFF_FFFF_FFFF;
        if (exponent != 0) mantissa |= 1UL << 52;
        return (mantissa, Math.Max(exponent, 1) - 1075, bits >> 63 != 0);
    }
}
