using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

[Collection("console")]
public class ModuleGlobalWriteRunTests
{
    [Fact]
    public void Qualified_module_var_assign_compound_increment_and_place_run()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/counter.lyr", """
                pub var count: int = 1;
                """),
            ("src/main.lyr", """
                import std.io { println };
                import app.counter;

                fn bump(&v: int): void {
                    v += 10;
                }

                fn main(): void {
                    counter.count = 5;
                    counter.count += 2;
                    counter.count++;
                    bump(&counter.count);
                    println(f"{counter.count}");
                }
                """));
        Assert.Equal("18\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void Qualified_module_let_write_fails_with_immutable_declaration_note()
    {
        var dir = Package(("lyric.toml", AppManifest),
            ("src/counter.lyr", """
                pub let fixedValue: int = 3;
                """),
            ("src/main.lyr", """
                import std.io { println };
                import app.counter;

                fn main(): void {
                    counter.fixedValue = 9;
                    println(f"{counter.fixedValue}");
                }
                """));
        var (exit, _, err) = Run("check", "-C", dir);
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-SEM0019", err);
        Assert.Contains("declared immutable here", err);
    }
}
