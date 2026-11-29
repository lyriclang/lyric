using Lyric5.Toolchain;
using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// General shared-library primitives: dynamic shared runtime (<c>--runtime=shared</c>),
/// <c>[lib]</c> manifest targets, <c>@Layout(C) interface</c> vtables, 3-tier library unloading,
/// and response-file archiving (#746).
/// </summary>
[Collection("console")]
public class SharedLibraryTests
{
    private static string OutOf(string dir, string profile = "debug") =>
        Path.Combine(dir, "out", profile, Target.Host.Triple);

    [Fact]
    public void Archive_uses_response_file_when_command_line_exceeds_limit()
    {
        var zig = CCompiler.Locate(CCompilerKind.Zig) ?? throw new InvalidOperationException("zig is required");
        var root = Directory.CreateTempSubdirectory("lyric-ar-test-").FullName;
        var srcDir = Path.Combine(root, "src");
        Directory.CreateDirectory(srcDir);
        var cacheDir = Path.Combine(root, "cache");
        var build = new CBuild(zig, Target.Host, Profile.Debug, cacheDir);

        var units = new List<CUnit>();
        // Create enough uniquely named object files so total archive argv length exceeds 8000 chars.
        for (var i = 0; i < 120; i++)
        {
            var cPath = Path.Combine(srcDir, $"archive_response_file_long_module_unit_name_segment_{i:D4}.c");
            File.WriteAllText(cPath, $"int64_t sym_{i}(void) {{ return {i}; }}\n");
            units.Add(new CUnit(cPath, [], [], ExtraFlags: ["-include", "stdint.h"]));
        }

        var objs = build.Compile(units);
        Assert.True(objs.Sum(o => o.Length + 3) > 8000);

        var archivePath = Path.Combine(root, "out", "liblong.a");
        var built = build.Archive(objs, archivePath);
        Assert.True(File.Exists(built));
        Assert.True(new FileInfo(built).Length > 0);
    }

    [Fact]
    public void Shared_runtime_shares_gc_and_initializes_multiple_lyric_libraries()
    {
        var libADir = Package(
            ("lyric.toml", "[package]\nname = \"liba\"\nversion = \"0.1.0\"\n\n[lib]\nkind = [\"shared\"]\n"),
            ("src/lib.lyr", """
                import std.ffi { CStr };

                @Layout(C)
                pub interface Greeter {
                    fn greet(delta: int): int;
                    fn offset(): int;
                }

                let initOffset = [10, 20, 30].length();

                class Impl :: [Greeter] {
                    bonus: int,
                    pub fn greet(delta: int): int {
                        return delta + this.bonus;
                    }
                    pub fn offset(): int {
                        return initOffset + this.bonus;
                    }
                }

                @Export("liba_add_one")
                pub fn addOne(x: int): int {
                    return x + 1;
                }

                @Export("liba_make")
                pub fn make(bonus: int): Greeter {
                    return Impl { bonus = bonus };
                }

                """));
        var (exitA, _, errA) = Run("build", "-C", libADir, "--lib");
        Assert.True(exitA == 0, errA);

        var libBDir = Package(
            ("lyric.toml", "[package]\nname = \"libb\"\nversion = \"0.1.0\"\n"),
            ("src/lib.lyr", """
                let factor = [1, 2, 3, 4].length();

                @Export("libb_mul")
                pub fn mul(x: int): int {
                    return x * factor;
                }

                """));
        var (exitB, _, errB) = Run("build", "-C", libBDir, "--lib", "--shared", "--runtime", "shared");
        Assert.True(exitB == 0, errB);

        var ext = Target.Host.Os switch
        {
            TargetOs.Windows => "liba.dll",
            TargetOs.MacOs => "libliba.dylib",
            _ => "libliba.so",
        };
        var extB = Target.Host.Os switch
        {
            TargetOs.Windows => "libb.dll",
            TargetOs.MacOs => "liblibb.dylib",
            _ => "liblibb.so",
        };
        var pathA = Path.Combine(OutOf(libADir), ext).Replace("\\", "\\\\");
        var pathB = Path.Combine(OutOf(libBDir), extB).Replace("\\", "\\\\");

        var hostDir = Package(
            ("lyric.toml", AppManifest),
            ("src/main.lyr", $$"""
                import std.io { println };
                import std.math { pow };
                import std.ffi { Library, CStr };

                @Layout(C)
                pub interface Greeter {
                    fn greet(delta: int): int;
                    fn offset(): int;
                }

                fn main(): void {
                    using let a = try! Library.open("{{pathA}}");
                    using let b = try! Library.open("{{pathB}}");
                    let make = a.symbol<extern "C" fn(int) -> Greeter>("liba_make")!;
                    let addOne = a.symbol<extern "C" fn(int) -> int>("liba_add_one")!;
                    let mul = b.symbol<extern "C" fn(int) -> int>("libb_mul")!;
                    let g = make(5);
                    let p = pow(2.0, 3.0) as int;
                    println(f"{g.greet(4) + addOne(0)}|{g.offset()}|{mul(7)}|{p}");
                }

                """));

        var (buildExit, _, buildErr) = Run("build", "-C", hostDir, "--runtime", "shared");
        Assert.True(buildExit == 0, buildErr);
        var hostExe = Path.Combine(OutOf(hostDir), "app" + Target.Host.ExecutableSuffix);
        var run = ProcessRunner.Run(hostExe, [], TimeSpan.FromMinutes(1));
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("10|8|28|8\n", run.Stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Three_tier_unloading_protects_live_references_and_unloads_when_dropped()
    {
        var modDir = Package(
            ("lyric.toml", "[package]\nname = \"dynmod\"\nversion = \"0.1.0\"\n\n[lib]\nkind = [\"shared\"]\n"),
            ("src/lib.lyr", """
                @Layout(C)
                pub interface BoxedVal {
                    fn read(): int;
                }

                class Holder :: [BoxedVal] {
                    v: int,
                    pub fn read(): int {
                        return this.v;
                    }
                }

                let stateBias = [1, 2].length();

                @Export("dynmod_make")
                pub fn make(v: int): BoxedVal {
                    return Holder { v = v + stateBias };
                }

                @Export("dynmod_ping")
                pub fn ping(): int {
                    return 42;
                }

                """));
        var (exitM, _, errM) = Run("build", "-C", modDir, "--lib");
        Assert.True(exitM == 0, errM);

        var dllName = Target.Host.Os switch
        {
            TargetOs.Windows => "dynmod.dll",
            TargetOs.MacOs => "libdynmod.dylib",
            _ => "libdynmod.so",
        };
        var modPath = Path.Combine(OutOf(modDir), dllName).Replace("\\", "\\\\");

        var hostDir = Package(
            ("lyric.toml", AppManifest),
            ("src/main.lyr", $$"""
                import std.io { println };
                import std.ffi { Library };

                @Layout(C)
                pub interface BoxedVal {
                    fn read(): int;
                }

                @NoInline
                fn checkPinned(path: string): string {
                    let lib = try! Library.openResident(path);
                    let u = lib.tryUnload();
                    lib.close();
                    return match (u) {
                        .KeptByPlatform => "kept",
                        .Unloaded => "unloaded",
                        .StillReferenced(r) => f"ref:{r}",
                    };
                }

                @NoInline
                fn checkHeld(lib: Library): string {
                    let make = lib.symbol<extern "C" fn(int) -> BoxedVal>("dynmod_make")!;
                    let ping = lib.symbol<extern "C" fn() -> int>("dynmod_ping")!;
                    let held = make(8);
                    let res = lib.tryUnload();
                    let stillWorks = held.read() == 10 && ping() == 42;
                    return match (res) {
                        .StillReferenced(_) => if (stillWorks) "held-ok" else "held-broken",
                        .Unloaded => "wrongly-unloaded",
                        .KeptByPlatform => "kept",
                    };
                }

                @NoInline
                fn scrubStack(depth: int): int {
                    let v0 = depth;
                    let v1 = 0;
                    let v2 = 0;
                    let v3 = 0;
                    let v4 = 0;
                    let v5 = 0;
                    let v6 = 0;
                    let v7 = 0;
                    let acc = v0 + v1 + v2 + v3 + v4 + v5 + v6 + v7;
                    if (depth <= 0) {
                        return acc;
                    }
                    return scrubStack(depth - 1) + acc;
                }

                fn main(): void {
                    let dyn = try! Library.open("{{modPath}}");
                    let heldStatus = checkHeld(dyn);
                    let _ = scrubStack(24);
                    let afterDrop = dyn.tryUnload();
                    let finalStatus = match (afterDrop) {
                        .Unloaded => "unloaded",
                        .StillReferenced(r) => f"still:{r}",
                        .KeptByPlatform => "kept",
                    };
                    let pinStatus = checkPinned("{{modPath}}");
                    println(f"{pinStatus}|{heldStatus}|{finalStatus}");
                }

                """));

        var (buildExit, _, buildErr) = Run("build", "-C", hostDir, "--runtime", "shared");
        Assert.True(buildExit == 0, buildErr);
        var hostExe = Path.Combine(OutOf(hostDir), "app" + Target.Host.ExecutableSuffix);
        var run = ProcessRunner.Run(hostExe, [], TimeSpan.FromMinutes(1));
        Assert.True(run.ExitCode == 0, run.Stderr);
        var expected = Target.Host.Os == TargetOs.MacOs ? "kept|kept|kept\n" : "kept|held-ok|unloaded\n";
        Assert.Equal(expected, run.Stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Layout_c_interface_emits_c_header_vtable_and_works_from_c_host()
    {
        var libDir = Package(
            ("lyric.toml", "[package]\nname = \"ifacec\"\nversion = \"0.1.0\"\n"),
            ("src/lib.lyr", """
                @Layout(C)
                pub struct Vec2 {
                    x: int,
                    y: int,
                }

                @Layout(C)
                pub interface Accum {
                    fn add(delta: Vec2): Vec2;
                    fn total(): int;
                    fn bump(delta: int): void;
                }

                class SumAccum :: [Accum] {
                    var sx: int,
                    sy: int,
                    pub fn add(delta: Vec2): Vec2 {
                        return Vec2 { x = this.sx + delta.x, y = this.sy + delta.y };
                    }
                    pub fn total(): int {
                        return this.sx + this.sy;
                    }
                    pub fn bump(delta: int): void {
                        this.sx += delta;
                    }
                }

                @Export("ifacec_create")
                pub fn create(x: int, y: int): Accum {
                    return SumAccum { sx = x, sy = y };
                }

                """),
            ("host.c", """
                #include <stdio.h>
                #include "ifacec.h"

                int main(void) {
                    if (lyr_init(NULL) != LYR_OK) return 1;
                    ifacec_Accum acc = ifacec_create(1, 2);
                    ifacec_Vec2 d = { 4, 5 };
                    ifacec_Vec2 r = acc.vt->add(acc, d);
                    acc.vt->bump(acc, 10);
                    int64_t t = acc.vt->total(acc);
                    printf("%lld %lld %lld\n", (long long)r.x, (long long)r.y, (long long)t);
                    lyr_shutdown();
                    return 0;
                }

                """));

        var (exit, _, error) = Run("build", "-C", libDir, "--lib");
        Assert.True(exit == 0, error);
        var outDir = OutOf(libDir);
        var header = File.ReadAllText(Path.Combine(outDir, "ifacec.h"));
        Assert.Contains("typedef struct ifacec_Accum_vtable {", header);
        Assert.Contains("ifacec_Vec2 (*add)(ifacec_Accum self, ifacec_Vec2 delta);", header);
        Assert.Contains("void (*bump)(ifacec_Accum self, int64_t delta);", header);
        Assert.Contains("LYRIC_API ifacec_Accum ifacec_create(int64_t x, int64_t y);", header);

        var ran = ExportTests.BuildHost(libDir, [Path.Combine(outDir, "libifacec.a"), .. ExportTests.LinkArgs(libDir)]);
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        Assert.Equal("5 7 13\n", ran.Stdout.Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("@Layout(uint8)\npub interface Bad {\n    fn f(): void;\n}", "LYR-SEM0099", "laid out as C's vtable")]
    [InlineData("@Layout(C)\npub interface Bad {\n    static fn f(): void;\n}", "LYR-SEM0099", "cannot be static")]
    [InlineData("@Layout(C)\npub interface Bad {\n    fn f<T>(x: T): T;\n}", "LYR-SEM0099", "cannot be generic")]
    [InlineData("@Layout(C)\npub interface Bad {\n    fn f(): int throws Error;\n}", "LYR-SEM0099", "cannot declare 'throws'")]
    [InlineData("@Layout(C)\npub interface Bad {\n    fn f(s: string): void;\n}", "LYR-SEM0099", "does not hold")]
    public void Layout_c_interface_rejects_non_c_forms(string src, string code, string expected)
    {
        var dir = Package(("lyric.toml", "[package]\nname = \"badiface\"\nversion = \"0.1.0\"\n"), ("src/lib.lyr", src + "\n"));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.Equal(1, exit);
        Assert.Contains($"error[{code}]:", error);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Manifest_lib_kind_builds_multiple_artifacts_and_cross_windows_shared_runtime()
    {
        var dir = Package(
            ("lyric.toml", "[package]\nname = \"multilib\"\nversion = \"0.1.0\"\n\n[lib]\nkind = [\"static\", \"shared\"]\n"),
            ("src/lib.lyr", """
                @Export("ml_val")
                pub fn val(): int {
                    return 99;
                }

                """));
        var (exit, _, err) = Run("build", "-C", dir, "--lib");
        Assert.True(exit == 0, err);
        var outDir = OutOf(dir);
        Assert.True(File.Exists(Path.Combine(outDir, "libmultilib.a")));
        var sharedFile = Target.Host.Os switch
        {
            TargetOs.Windows => "multilib.dll",
            TargetOs.MacOs => "libmultilib.dylib",
            _ => "libmultilib.so",
        };
        Assert.True(File.Exists(Path.Combine(outDir, sharedFile)));

        // Cross-compile shared library + Windows shared runtime (lyric.dll + lyric.lib + multilib.dll)
        var (winExit, _, winErr) = Run("build", "-C", dir, "--lib", "--shared", "--runtime", "shared", "--target", "x86_64-windows-gnu");
        Assert.True(winExit == 0, winErr);
        var winOut = Path.Combine(dir, "out", "debug", "x86_64-windows-gnu");
        Assert.True(File.Exists(Path.Combine(winOut, "multilib.dll")));
        Assert.True(File.Exists(Path.Combine(winOut, "lyric.dll")));
        Assert.True(File.Exists(Path.Combine(winOut, "lyric.lib")));
    }

    [Fact]
    public void Verify_interface_accepts_matching_abi_and_rejects_mismatched_abi()
    {
        string BuildSharedLib(string name, string src)
        {
            var dir = Package(
                ("lyric.toml", $"[package]\nname = \"{name}\"\nversion = \"0.1.0\"\n\n[lib]\nkind = [\"shared\"]\n"),
                ("src/lib.lyr", src));
            var (exit, _, err) = Run("build", "-C", dir, "--lib");
            Assert.True(exit == 0, err);
            var file = Target.Host.Os switch
            {
                TargetOs.Windows => $"{name}.dll",
                TargetOs.MacOs => $"lib{name}.dylib",
                _ => $"lib{name}.so",
            };
            return Path.Combine(OutOf(dir), file).Replace("\\", "\\\\");
        }

        var okPath = BuildSharedLib("abiok", """
            @Layout(C)
            pub interface Greeter {
                fn greet(delta: int): int;
                fn offset(): int;
            }

            class Impl :: [Greeter] {
                bonus: int,
                pub fn greet(delta: int): int { return delta + this.bonus; }
                pub fn offset(): int { return this.bonus; }
            }

            @Export("abiok_make")
            pub fn make(bonus: int): Greeter {
                return Impl { bonus = bonus };
            }

            """);

        var badSigPath = BuildSharedLib("abibadsig", """
            @Layout(C)
            pub interface Greeter {
                fn greet(delta: uint8): int;
                fn offset(): int;
            }

            class Impl :: [Greeter] {
                bonus: int,
                pub fn greet(delta: uint8): int { return (delta as int) + this.bonus; }
                pub fn offset(): int { return this.bonus; }
            }

            @Export("abibadsig_make")
            pub fn make(bonus: int): Greeter {
                return Impl { bonus = bonus };
            }

            """);

        var badNamePath = BuildSharedLib("abibadname", """
            @Layout(C)
            pub interface Greeter {
                fn salute(delta: int): int;
                fn offset(): int;
            }

            class Impl :: [Greeter] {
                bonus: int,
                pub fn salute(delta: int): int { return delta + this.bonus; }
                pub fn offset(): int { return this.bonus; }
            }

            @Export("abibadname_make")
            pub fn make(bonus: int): Greeter {
                return Impl { bonus = bonus };
            }

            """);

        var missingPath = BuildSharedLib("abimissing", """
            @Export("abimissing_ping")
            pub fn ping(): int { return 1; }

            """);

        var hostDir = Package(
            ("lyric.toml", AppManifest),
            ("src/main.lyr", $$"""
                import std.io { println, IoError };
                import std.ffi { Library };

                @Layout(C)
                pub interface Greeter {
                    fn greet(delta: int): int;
                    fn offset(): int;
                }

                fn runVerify(lib: Library): string throws IoError {
                    try lib.verifyAbi();
                    try lib.verifyInterface<Greeter>();
                    return "ok";
                }

                fn checkMismatch(path: string): string {
                    using let lib = try! Library.open(path);
                    return try runVerify(lib) catch (e: IoError) { e.detail };
                }

                fn main(): void {
                    using let okLib = try! Library.open("{{okPath}}");
                    try! okLib.verifyAbi();
                    try! okLib.verifyInterface<Greeter>();
                    let make = okLib.symbol<extern "C" fn(int) -> Greeter>("abiok_make")!;
                    let g = make(5);
                    let sigErr = checkMismatch("{{badSigPath}}");
                    let nameErr = checkMismatch("{{badNamePath}}");
                    let missErr = checkMismatch("{{missingPath}}");
                    println(f"{g.greet(4)}|{sigErr}|{nameErr}|{missErr}");
                }

                """));

        var (buildExit, _, buildErr) = Run("build", "-C", hostDir, "--runtime", "shared");
        Assert.True(buildExit == 0, buildErr);
        var hostExe = Path.Combine(OutOf(hostDir), "app" + Target.Host.ExecutableSuffix);
        var run = ProcessRunner.Run(hostExe, [], TimeSpan.FromMinutes(1));
        Assert.True(run.ExitCode == 0, run.Stderr);
        var parts = run.Stdout.Replace("\r\n", "\n").Trim().Split('|');
        Assert.Equal(4, parts.Length);
        Assert.Equal("9", parts[0]);
        Assert.Contains("interface 'Greeter' ABI mismatch", parts[1]);
        Assert.Contains("interface 'Greeter' ABI mismatch", parts[2]);
        Assert.Contains("does not export interface 'Greeter'", parts[3]);
    }
}
