using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>bits</c>: fields that are ranges of one integer's bits, with C as the oracle for the integer
/// each side reads of what the other wrote.
/// </summary>
[Collection("console")]
public class BitsTests
{
    private const string Manifest = AppManifest + "\n[native]\nsources = [\"native/*.c\"]\n";

    private const string C = """
        #include <stdint.h>
        /* ready: bit 0, mode: bits 1..3, speed: bits 4..5, offset: bits 8..11 (signed), count: 16..31 */
        uint32_t control_make(void) { return 1u | (5u << 1) | (1u << 4) | (0xDu << 8) | (700u << 16) | (1u << 31 >> 31 << 7); }
        uint32_t control_read(const uint32_t *c) { return *c; }
        void control_set(uint32_t *c, uint32_t v) { *c = v; }
        static uint32_t reg = 1u;
        uint32_t *control_reg(void) { return &reg; }
        uint32_t control_peek(void) { return reg; }
        """;

    private static string Program(string lyric) => Package(
        ("lyric.toml", Manifest), ("native/bits.c", C), ("src/main.lyr", lyric));

    [Fact]
    public void Fields_are_read_and_written_as_bits_of_one_integer()
    {
        var dir = Program("""
            import std.ffi;
            import std.core { sizeOf };
            import std.io { println };

            enum Speed { Slow, Fast, Turbo }

            bits Control: uint32 {
                ready: bool at 0,
                mode: uint8 at 1..=3,
                speed: ?Speed at 4..=5,
                offset: int8 at 8..=11,
                count: uint16 at 16..=31,
            }

            extern "C" {
                fn control_make(): Control;
                fn control_read(c: *Control): uint32;
                fn control_set(c: *mut Control, v: uint32): void;
                fn control_reg(): *mut Control;
                fn control_peek(): uint32;
            }

            struct Device { var control: Control }

            fn show(c: Control): string {
                let speed = match (c.speed) { null => "none", s => match (s) { Speed.Slow => "slow", Speed.Fast => "fast", Speed.Turbo => "turbo" } };
                return f"{c.ready} {c.mode} {speed} {c.offset} {c.count} {c as uint32}";
            }

            fn main(): void {
                println(f"{sizeOf<Control>()}");
                println(show(control_make()));
                var c = Control { ready = true, mode = 3u8, speed = Speed.Turbo, offset = -8i8, count = 65535u16 };
                println(show(c));
                println(f"{control_read(&c)}");
                c.mode += 2u8;
                c.ready = false;
                c.speed ??= Speed.Slow;
                c.speed = Speed.Fast;
                c.offset = 7i8;
                println(show(c));
                control_set(&c, 0xFFFFFFFFu32);
                println(show(c));
                var d = Device { control = Control { } };
                d.control.mode = 7u8;
                d.control.count += 1u16;
                let kept = d.control;
                d.control.mode = 1u8;
                println(f"{kept.mode} {d.control.mode} {d.control as uint32} {(17u32 as Control).mode}");
                let reg = control_reg();
                unsafe {
                    reg.mode = 6u8;
                    reg.count += 2u16;
                    println(f"{reg.ready} {reg.mode} {control_peek()}");
                }
                let big = 8u8;
                d.control.mode = big;
            }
            """);
        try
        {
            var (exit, _, error) = Run("build", "-C", dir);
            Assert.True(exit == 0, error);
            var host = Lyric5.Toolchain.Target.Host;
            var ran = Lyric5.Toolchain.ProcessRunner.Run(
                Path.Combine(dir, "out", "debug", host.Triple, "app" + host.ExecutableSuffix), [], TimeSpan.FromMinutes(1));
            Assert.NotEqual(0, ran.ExitCode);
            Assert.Contains("4\ntrue 5 fast -3 700 45878683\ntrue 3 turbo -8 65535 4294903847\n4294903847\n"
                + "false 5 fast 7 65535 4294903578\ntrue 7 none -1 65535 4294967295\n7 1 65538 0\ntrue 6 131085\n",
                ran.Stdout.Replace("\r", ""));
            Assert.Contains("LYR-RT0008]: a value does not fit the 3 bits of 'mode'", ran.Stderr);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Unnamed_bits_stay_and_Debug_reaches_through_a_struct()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };

            bits E: uint32 { mode: uint8 at 1..=3 }
            union U { i: int64, d: float64 }
            struct T { kind: uint8, u: U, e: E }

            fn main(): void {
                var e = 0xFFFF_FFFFu32 as E;
                e.mode = 0u8;
                println(f"{e as uint32}");
                let t = T { kind = 1u8, u = U { i = 7 }, e = e };
                println(f"{t:?}");
                println(f"{t.u:?} {t.e:?}");
            }
            """));
        try
        {
            Assert.Equal("4294967281\nT { kind = 1, u = U { .. }, e = E { mode = 0 } (raw 4294967281) }\nU { .. } E { mode = 0 } (raw 4294967281)\n",
                BuildAndRun(dir, "app", "build", "-C", dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("fn f(): void { let c = C { mode = 8u8 }; }", "LYR-SEM0099]: 'mode' is 3 bits and holds 0 to 7, not 8")]
    [InlineData("fn f(): void { var c = C {}; c.mode = 9; }", "LYR-SEM0099]: 'mode' is 3 bits and holds 0 to 7, not 9")]
    [InlineData("fn f(c: C): void { let d = c with { ready = true }; }", "LYR-SEM0116]")]
    [InlineData("fn f(c: C): void { let e = c == c; }", "write 'extend C :: [Equatable]'")]
    [InlineData("fn f(c: C): void { match (c) { C { mode = 1u8 } => {}, _ => {} } }", "LYR-SEM0031]: 'C' is no struct")]
    [InlineData("fn f(c: C): void { let w = c as uint8; }", "LYR-SEM0006]")]
    [InlineData("fn f(): void { let c = C {}; c.ready = true; }", "LYR-SEM0019]")]
    [InlineData("fn set(&v: uint8): void { v = 1u8; }\nfn f(): void { var c = C {}; set(&c.mode); }", "'mode' is bits of 'C' and has no address")]
    [InlineData("fn f(): void { var c = C {}; c.speed = null; }\n", "'speed' is written a 'T': 'null' is only read")]
    [InlineData("fn f(o: ?T): void { var c = C {}; c.speed = o; }", "'speed' is written a 'T'")]
    [InlineData("fn f(o: ?T): void { var c = C {}; c.speed ??= o; }", "'speed' is written a 'T'")]
    [InlineData("fn f(): void { let c = C { speed = null }; }", "'speed' is written a 'T'")]
    [InlineData("fn f(p: *mut C): void { unsafe { p.speed = null; } }", "'speed' is written a 'T'")]
    [InlineData("fn f(p: *mut C): void { unsafe { p.mode = 9; } }", "holds 0 to 7, not 9")]
    [InlineData("type FILE;", "stands in an 'extern \"C\"' block")]
    [InlineData("bits E { a: S at 0..=1 }", "LYR-PAR")]
    [InlineData("bits E: uint32 { a: S at 0..=1 }", "LYR-SEM0099]: 'bits E' holds no 'S' in 2 bits: not every pattern names a variant")]
    [InlineData("bits E: uint32 { a: ?T at 0 }", "LYR-SEM0099]: 'bits E' holds no '?T' in 1 bit: every pattern names a variant")]
    [InlineData("bits E: uint32 { a: uint8 at 0..=3, b: bool at 3 }", "LYR-SEM0099]: 'bits E' gives a bit of 'b' to another field")]
    [InlineData("bits E: uint8 { a: bool at 8 }", "LYR-SEM0099]: 'bits E' has no bit 8")]
    [InlineData("bits E: int32 { a: bool at 0 }", "LYR-SEM0099]: 'bits E' is stored in 'int32'")]
    [InlineData("bits E: uint32 { a: float64 at 0..=3 }", "LYR-SEM0099]: 'bits E' holds no 'float'")]
    [InlineData("bits E: uint32 { a: bool at 0..=1 }", "a 'bool' is one bit")]
    [InlineData("bits E: uint32 { }", "LYR-SEM0099]: 'bits E' has no field")]
    public void What_bits_may_not_do_is_refused(string lyric, string message)
    {
        var dir = Program($$"""
            enum S { A, B, D }
            enum T { A, B }
            bits C: uint32 { ready: bool at 0, mode: uint8 at 1..=3, speed: ?T at 4..=5 }

            {{lyric}}

            fn main(): void {
            }
            """);
        try
        {
            var (exit, _, stderr) = Run("check", "-C", dir);
            Assert.NotEqual(0, exit);
            Assert.Contains(message, stderr);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_names_stay_usable()
    {
        var dir = Program("""
            fn main(): void {
                let bits = 1;
                let at = bits + 1;
                let _ = at;
            }
            """);
        try
        {
            var (exit, _, stderr) = Run("check", "-C", dir);
            Assert.True(exit == 0, stderr);
        }
        finally { Directory.Delete(dir, true); }
    }
}
