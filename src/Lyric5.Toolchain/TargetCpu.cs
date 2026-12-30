using System.Collections.Concurrent;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;

namespace Lyric5.Toolchain;

/// <summary>
/// The CPU a build may assume: the profile's field <c>targetCpu</c> and the flag
/// <c>--target-cpu</c>. <c>baseline</c>, what every machine of the target has, unless one of them
/// says more: a level of x86-64 (<c>x86-64-v2</c> to <c>x86-64-v4</c>) or, on the command line
/// alone, <c>native</c>, the CPU of the machine that builds.
/// </summary>
public static class TargetCpus
{
    public const string Baseline = "baseline";
    public const string Native = "native";

    public static readonly IReadOnlyList<string> All = [Baseline, "x86-64-v2", "x86-64-v3", "x86-64-v4", Native];

    /// <summary>The values as a sentence names them.</summary>
    public const string Listed = "baseline, x86-64-v2, x86-64-v3, x86-64-v4 or native";

    /// <summary>Why <paramref name="cpu"/> is nothing a build for <paramref name="target"/> can
    /// assume, or <c>null</c> where it is: a level of x86-64 is a level of x86-64 alone, and
    /// <c>native</c> is the CPU of this machine, of no other target.</summary>
    public static string? Refusal(string cpu, Target target)
    {
        if (cpu == Baseline) return null;
        if (cpu == Native)
            return target.IsHost ? null
                : $"the target CPU 'native' is this machine's, and the build is for {target.Triple}: baseline{Levels(target)}";
        return target.Arch == "x86_64" ? null
            : $"the target CPU '{cpu}' is a level of x86-64, and the build is for {target.Triple}: baseline{(target.IsHost ? " or native" : "")}";
    }

    private static string Levels(Target target) =>
        target.Arch == "x86_64" ? ", x86-64-v2, x86-64-v3 or x86-64-v4" : "";

    /// <summary>The level of x86-64 <paramref name="cpu"/> promises: 1 for the baseline, and for
    /// <c>native</c> the level of this machine.</summary>
    public static int Level(string cpu) => cpu switch
    {
        "x86-64-v2" => 2,
        "x86-64-v3" => 3,
        "x86-64-v4" => 4,
        Native => HostLevel,
        _ => 1,
    };

    /// <summary>The level of x86-64 this machine's CPU reaches, 1 to 4; 1 on another architecture.</summary>
    public static int HostLevel =>
        !(X86Base.IsSupported && Sse3.IsSupported && Ssse3.IsSupported && Sse41.IsSupported && Sse42.IsSupported && Popcnt.IsSupported) ? 1
        : !(Avx.IsSupported && Avx2.IsSupported && Bmi1.IsSupported && Bmi2.IsSupported && Fma.IsSupported && Lzcnt.IsSupported) ? 2
        : !(Avx512F.IsSupported && Avx512BW.IsSupported && Avx512CD.IsSupported && Avx512DQ.IsSupported && Avx512F.VL.IsSupported) ? 3
        : 4;

    /// <summary>What the C compiler's command line says for <paramref name="cpu"/>, or
    /// <c>null</c> where it says nothing: zig names the CPU always, its own default being the
    /// machine's, and spells a level with '_'; gcc and clang build for the baseline unasked.</summary>
    public static string? Flag(CCompiler compiler, Target target, string cpu)
    {
        if (compiler.Kind == CCompilerKind.Zig) return "-mcpu=" + (cpu == Baseline ? Baseline : cpu.Replace('-', '_'));
        if (cpu == Baseline) return null;
        return (target.Arch == "x86_64" ? "-march=" : "-mcpu=") + cpu;
    }

    /// <summary>The C of the check a program built beyond the baseline runs before anything of
    /// it: a constructor that asks the CPU for <paramref name="level"/> and ends the process where
    /// it lacks it. Compiled for the baseline (<see cref="CUnit.Baseline"/>).</summary>
    public static string CheckSource(string cpu, int level)
    {
        var needs = cpu == Native
            ? $"the CPU of the machine that built it (x86-64-v{level})"
            : $"{cpu} (targetCpu)";
        return $$"""
            /* Written by lyric: see TargetCpus.CheckSource. */
            #include <cpuid.h>
            #include <stdio.h>
            #include <stdlib.h>

            #define LEVEL {{level}}

            static int lyr_cpu_has(void) {
                unsigned a, b, c, d, one, extended, low, high;
                if (!__get_cpuid(1, &a, &b, &one, &d)) return 0;
                if (!__get_cpuid(0x80000001u, &a, &b, &extended, &d)) return 0;
                /* v2: SSE3, SSSE3, CMPXCHG16B, SSE4.1, SSE4.2, POPCNT and LAHF */
                const unsigned v2 = 1u << 0 | 1u << 9 | 1u << 13 | 1u << 19 | 1u << 20 | 1u << 23;
                if ((one & v2) != v2 || !(extended & 1u << 0)) return 0;
                if (LEVEL < 3) return 1;
                /* v3: FMA, MOVBE, OSXSAVE, AVX, F16C and LZCNT; the system saving the YMM registers */
                const unsigned v3 = 1u << 12 | 1u << 22 | 1u << 27 | 1u << 28 | 1u << 29;
                if ((one & v3) != v3 || !(extended & 1u << 5)) return 0;
                __asm__ volatile("xgetbv" : "=a"(low), "=d"(high) : "c"(0));
                if ((low & 6u) != 6u) return 0;
                if (!__get_cpuid_count(7, 0, &a, &b, &c, &d)) return 0;
                const unsigned seven = 1u << 3 | 1u << 5 | 1u << 8; /* BMI1, AVX2, BMI2 */
                if ((b & seven) != seven) return 0;
                if (LEVEL < 4) return 1;
                /* v4: AVX-512 F, DQ, CD, BW, VL, and the system saving their registers */
                const unsigned v4 = 1u << 16 | 1u << 17 | 1u << 28 | 1u << 30 | 1u << 31;
                return (b & v4) == v4 && (low & 0xE6u) == 0xE6u;
            }

            /* 101, the earliest priority a program may name: before the constructors of the packages' C,
               which is compiled for the CPU asked about */
            __attribute__((constructor(101))) static void lyr_cpu_require(void) {
                if (lyr_cpu_has()) return;
                fputs("lyric: this program is built for {{needs}}, which this CPU does not have; "
                      "build it again with --target-cpu baseline\n", stderr);
                fflush(stderr);
                _Exit(101);
            }

            """;
    }

    private static readonly ConcurrentDictionary<string, string> NativeKeys = new(StringComparer.Ordinal);

    /// <summary>What a cache key holds for <c>native</c>: the word and a fingerprint of what the
    /// compiler takes this machine's CPU to be — the macros it predefines for it. A cache that
    /// another machine reads, or this one with another CPU, then answers nothing built for this one.
    /// Asked once a process, never remembered beyond it.</summary>
    public static string NativeKey(CCompiler compiler, Target target) =>
        NativeKeys.GetOrAdd(compiler.Identity, _ =>
        {
            var dir = Path.Combine(Path.GetTempPath(), $"lyric-cpu-{Environment.ProcessId}-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(dir);
                var source = Path.Combine(dir, "cpu.c");
                File.WriteAllText(source, "");
                var arguments = new List<string>();
                if (compiler.Kind == CCompilerKind.Zig) arguments.Add("cc");
                arguments.AddRange([Flag(compiler, target, Native)!, "-dM", "-E", source]);
                var result = ProcessRunner.Run(compiler.Path, arguments, TimeSpan.FromSeconds(120), dir);
                if (result.ExitCode != 0)
                    throw new CBuildException($"{compiler.Name} does not say what this machine's CPU is: {(result.Stderr + result.Stdout).Trim()}");
                // the order of the macros is the compiler's own; the set is the CPU
                var macros = string.Join('\n', result.Stdout.Split('\n').Select(line => line.TrimEnd('\r')).Order(StringComparer.Ordinal));
                return "-mcpu=native:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(macros)))[..16];
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        });

    /// <summary>The CPU as a cache key holds it.</summary>
    public static string Key(CCompiler compiler, Target target, string cpu) =>
        cpu == Native ? NativeKey(compiler, target) : "-mcpu=" + cpu;
}
