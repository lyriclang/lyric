using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

[Collection("console")]
public class LocalImportAndForbidTests
{
    [Fact]
    public void Local_block_imports_compile_to_C_and_execute_with_extensions_and_aliases()
    {
        const string helpers = """
            pub let baseOffset: int = 10;

            pub fn compute(n: int): int {
                return n + baseOffset;
            }

            extend int {
                pub fn tripled(): int {
                    return this * 3;
                }
            }
            """;
        const string main = """
            import std.io { println };

            fn runMath(): int {
                import std.math { abs };
                return abs(-5);
            }

            fn runSelf(): int {
                import self.helpers { compute, baseOffset };
                import self.helpers as h;
                return compute(2) + h.baseOffset + 4.tripled();
            }

            fn main(): void {
                println(f"{runMath()} {runSelf()}");
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/helpers.lyr", helpers), ("src/main.lyr", main));
        Assert.Equal("5 34\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void ForbidImport_blocks_forbidden_modules_and_submodules_and_allows_override_via_Allow()
    {
        const string secret = """
            pub fn token(): string {
                return "ok";
            }
            """;
        const string forbiddenTop = """
            @ForbidImport("std.fs")
            module;

            import std.fs { exists };

            fn main(): void {
                let _ = exists(".");
            }
            """;
        var d1 = Package(("lyric.toml", AppManifest), ("src/main.lyr", forbiddenTop));
        var (e1, _, err1) = Run("build", "-C", d1);
        Assert.Equal(1, e1);
        Assert.Contains("error[LYR-SEM0239]", err1);

        const string forbiddenSubmodule = """
            @ForbidImport("app.secret")
            module;

            import self.secret.sub { subToken };

            fn main(): void {
                let _ = subToken();
            }
            """;
        var d2 = Package(
            ("lyric.toml", AppManifest),
            ("src/secret.lyr", secret),
            ("src/secret/sub.lyr", "pub fn subToken(): string { return \"sub\"; }\n"),
            ("src/main.lyr", forbiddenSubmodule));
        var (e2, _, err2) = Run("build", "-C", d2);
        Assert.Equal(1, e2);
        Assert.Contains("error[LYR-SEM0239]", err2);

        const string allowedBoundary = """
            @ForbidImport("std.fs")
            @ForbidImport("app.secret")
            module;

            import std.io { println };

            @Allow("forbidden-import")
            fn readBoundary(): string {
                import self.secret { token };
                import std.fs { exists };
                let ok = exists(".");
                return f"{token()}:{ok}";
            }

            fn main(): void {
                println(readBoundary());
            }
            """;
        var d3 = Package(
            ("lyric.toml", AppManifest),
            ("src/secret.lyr", secret),
            ("src/main.lyr", allowedBoundary));
        Assert.Equal("ok:true\n", BuildAndRun(d3, "app", "build", "-C", d3));
    }
}
