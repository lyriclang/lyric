using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A coroutine is a shape (05 §13 rule 6): a block on <c>Coroutine&lt;Y, R&gt;</c> gives it an
/// interface, and a value of that interface is made from it. A call of the block's member compiled,
/// while the assignment was refused (<c>LYR-SEM0001</c>).
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class CoroutineInterfaceTests
{
    [Fact]
    public void A_coroutine_is_a_value_of_the_interfaces_its_blocks_give()
    {
        var main = """
            import std.io { println };

            interface Named { fn name(): string; }
            interface Tagged { fn tag(): string; }

            extend<Y, R> Coroutine<Y, R> :: Named {
                fn name(): string { return "co"; }
            }

            extend<T :: [Named]> T :: [Tagged] {
                fn tag(): string { return "tagged " + this.name(); }
            }

            class Boom :: Error { fn message(): string { return "boom"; } }

            fn count(): Coroutine<int> { yield 1; }
            fn other(): Coroutine<string, int> { yield "a"; return 7; }
            fn failing(): Coroutine<int> throws Boom { yield 1; throw Boom {}; }

            fn takes(n: Named): void { println(n.name()); }
            fn show(t: Tagged): void { println(t.tag()); }

            fn main(): void {
                let n: Named = count();
                println(n.name());
                takes(other());
                takes(failing());
                show(count());
                let many: Named[] = [count(), other()];
                println(many[1].name());
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var output = BuildAndRun(dir, "app", "build", "-C", dir);
        Assert.Equal("co\nco\nco\ntagged co\nco\n", output);
    }
}
