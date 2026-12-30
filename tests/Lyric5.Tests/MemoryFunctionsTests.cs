using Lyric5.Build;
using Lyric5.Toolchain;
using Profile = Lyric5.Toolchain.Profile;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>The runtime's own <c>memset</c> and <c>memcmp</c> (<c>runtime/src/mem.c</c>), which stand
/// in for the byte loops zig links on Windows and musl.</summary>
[Collection("console")]
public class MemoryFunctionsTests
{
    private const string Harness = """
        #include <stddef.h>
        #include <stdint.h>
        #include <stdio.h>
        #include <string.h>

        extern __typeof__(memset) lyr_mem_set;
        extern __typeof__(memcmp) lyr_mem_cmp;

        #define FAIL(...) do { printf(__VA_ARGS__); return 1; } while (0)

        static uint8_t one[1 << 20], other[1 << 20];

        static int sign(int x) { return x < 0 ? -1 : x > 0; }

        int main(void)
        {
            void *volatile set = (void *)&memset, *volatile cmp = (void *)&memcmp;
            if (set != (void *)&lyr_mem_set) FAIL("another memset is linked\n");
            if (cmp != (void *)&lyr_mem_cmp) FAIL("another memcmp is linked\n");

            for (size_t length = 0; length <= 130; length++) {
                for (size_t from = 0; from < 17; from++) {
                    size_t start = 64 + from;
                    for (size_t i = 0; i < 320; i++) one[i] = 0x11;
                    if (memset(one + start, 0x1CD, length) != one + start) FAIL("memset %zu+%zu: answer\n", length, from);
                    for (size_t i = 0; i < 320; i++) {
                        uint8_t wanted = i >= start && i < start + length ? 0xCD : 0x11;
                        if (one[i] != wanted) FAIL("memset %zu+%zu: byte %zu\n", length, from, i);
                    }
                }
                for (size_t from = 0; from < 9; from++) {
                    uint8_t *a = one + 64 + from, *b = other + 64 + (from * 5) % 9;
                    for (size_t i = 0; i < length; i++) a[i] = b[i] = (uint8_t)(i * 37 + 100);
                    a[length] = 1, b[length] = 2, a[-1] = 3, b[-1] = 4;
                    if (memcmp(a, b, length) != 0) FAIL("memcmp %zu+%zu: equal\n", length, from);
                    for (size_t at = 0; at < length; at++) {
                        uint8_t keepA = a[at], keepB = b[at], lastA = a[length - 1], lastB = b[length - 1];
                        /* a later byte that differs the other way does not count */
                        a[length - 1] = 0xFF, b[length - 1] = 0;
                        a[at] = 0x7F, b[at] = 0x80;
                        if (sign(memcmp(a, b, length)) != -1) FAIL("memcmp %zu+%zu at %zu: less\n", length, from, at);
                        if (sign(memcmp(b, a, length)) != 1) FAIL("memcmp %zu+%zu at %zu: greater\n", length, from, at);
                        a[length - 1] = lastA, b[length - 1] = lastB;
                        a[at] = keepA, b[at] = keepB;
                    }
                }
            }

            /* large blocks: a memset compiled back into a call of itself does not come out of these */
            volatile size_t large = sizeof one - 3;
            memset(one, 0xEE, sizeof one);
            memset(other, 0xEE, sizeof other);
            memset(one + 1, 0, large);
            memset(other + 1, 0, large);
            if (memcmp(one, other, sizeof one) != 0) FAIL("large: equal\n");
            for (size_t i = 0; i < sizeof one; i++)
                if (one[i] != (i >= 1 && i < 1 + large ? 0 : 0xEE)) FAIL("large: byte %zu\n", i);
            other[sizeof other - 4] = 0x80;
            if (sign(memcmp(one, other, sizeof one)) != -1) FAIL("large: less\n");

            printf("ok\n");
            return 0;
        }
        """;

    /// <summary>A target of this machine's that the functions are built for; none on macOS.</summary>
    private static Target? Runnable =>
        OperatingSystem.IsWindows() ? Target.Host
        : OperatingSystem.IsLinux() ? Target.Parse($"{Target.Host.Arch}-linux-musl")
        : null;

    [Theory]
    [InlineData("release", false)]
    [InlineData("debug", false)]
    [InlineData("release", true)]
    public void The_runtimes_functions_are_linked_and_do_what_the_C_ones_do(string name, bool lto)
    {
        var compiler = CCompiler.Locate();
        if (Runnable is not { } target || compiler is not { Kind: CCompilerKind.Zig }) return;
        var profile = BuildProfile.Named(name)! with { Lto = lto };
        var dir = TestDirectories.Fresh("lyric5-mem-");
        var source = Path.Combine(dir, "harness.c");
        File.WriteAllText(source, Harness);
        var build = new CBuild(compiler, target, profile, Path.Combine(dir, "cache"));
        var harness = build.Compile([new CUnit(source, [], [], ExtraFlags: ["-fno-builtin"])]);
        var runtime = RuntimeArchive.For(compiler, target, profile, "0.0.0-memory-test");
        var program = build.LinkExecutable([.. harness, runtime], Path.Combine(dir, "harness" + target.ExecutableSuffix));
        var result = ProcessRunner.Run(program, [], TimeSpan.FromMinutes(2));
        Assert.Equal("ok\n", result.Stdout.Replace("\r\n", "\n"));
        Assert.Equal(0, result.ExitCode);
    }

    /// <summary>A program that names neither function of the runtime's own takes its <c>mem.o</c> for
    /// <c>memset</c> and <c>memcmp</c> alone: the PDB lists the objects that were linked. zig's are
    /// weak, so the ones of an object that is linked are the ones called.</summary>
    [Theory]
    [InlineData("--release")]
    [InlineData("--release", "--lto")]
    [InlineData("--profile", "debug")]
    [InlineData("--target-cpu", "baseline")]
    [InlineData("--release", "--target-cpu", "native")]
    public void A_Lyric_program_on_Windows_is_linked_with_them(params string[] options)
    {
        if (!OperatingSystem.IsWindows() || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            fn main(): void {
                let name = "lyric";
                println(f"{name == "lyric"} {[0] * 100}".length() > 0);
            }

            """));
        var (exit, _, error) = RunRaw(["build", "-C", dir, .. options]);
        Assert.True(exit == 0, error);
        var symbols = Directory.GetFiles(Path.Combine(dir, "out"), "app.pdb", SearchOption.AllDirectories).Single();
        var result = ProcessRunner.Run(Path.ChangeExtension(symbols, ".exe"), [], TimeSpan.FromMinutes(1));
        Assert.Equal("true\n", result.Stdout.Replace("\r\n", "\n"));
        Assert.Matches("mem-[0-9a-f]{8,}[^\\\\/]*\\.o", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(symbols)));
    }

    /// <summary>A shared library exports its API, not these.</summary>
    [Fact]
    public void A_shared_library_on_Windows_does_not_export_them()
    {
        if (!OperatingSystem.IsWindows() || CCompiler.Locate() is not { Kind: CCompilerKind.Zig }) return;
        var dir = Package(("lyric.toml", AppManifest), ("src/lib.lyr", """
            @Export("twice")
            pub fn twice(n: int): int {
                return n * 2;
            }

            """));
        var (exit, _, error) = RunRaw("build", "-C", dir, "--lib", "--shared");
        Assert.True(exit == 0, error);
        var imports = Directory.GetFiles(Path.Combine(dir, "out"), "*.lib", SearchOption.AllDirectories)
            .Select(file => System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file))).Single(text => text.Contains("twice"));
        Assert.DoesNotContain("memset", imports);
        Assert.DoesNotContain("memcmp", imports);
        Assert.DoesNotContain("lyr_mem_", imports);
    }

    [Theory]
    [InlineData("x86_64-windows-gnu", CCompilerKind.Zig, true)]
    [InlineData("aarch64-windows-gnu", CCompilerKind.Zig, true)]
    [InlineData("x86_64-linux-musl", CCompilerKind.Zig, true)]
    [InlineData("x86_64-linux-gnu", CCompilerKind.Zig, false)]
    [InlineData("aarch64-macos", CCompilerKind.Zig, false)]
    [InlineData("x86_64-windows-gnu", CCompilerKind.Clang, false)]
    [InlineData("x86_64-windows-gnu", CCompilerKind.Gcc, false)]
    public void They_are_part_of_the_runtime_only_where_zigs_are_slow(string triple, CCompilerKind compiler, bool part)
    {
        var units = RuntimeLayout.Units(RuntimeArchive.SourceRoot()!, compiler, Target.Parse(triple), Collector.Immix);
        Assert.Equal(part, units.Any(unit => Path.GetFileName(unit.Source) == RuntimeLayout.MemoryFunctions));
    }

    /// <summary>A static library's C host has its own <c>memset</c>.</summary>
    [Fact]
    public void A_static_librarys_runtime_objects_leave_them_out()
    {
        var compiler = CCompiler.Locate();
        if (compiler is not { Kind: CCompilerKind.Zig }) return;
        var objects = RuntimeArchive.Objects(compiler, Target.Host, Profile.Release, "0.0.0-memory-test");
        Assert.NotEmpty(objects);
        Assert.DoesNotContain(objects, path => Path.GetFileName(path).StartsWith("mem-", StringComparison.Ordinal));
    }
}
