using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A <c>Slice&lt;T&gt;</c> made into a value of an interface that an <c>extend</c> block gives it
/// compiles and dispatches. The block's conformance was proved, but the tables of the shapes left
/// it out: the verifier refused the value, and a release compiler wrote C naming a missing table.
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class SliceInterfaceTests
{
    [Fact]
    public void A_slice_is_a_value_of_the_interfaces_its_blocks_give()
    {
        var main = """
            import std.io { println };

            interface Named { fn name(): string; }
            interface Tagged { fn tag(): int; }

            extend<T> Slice<T> :: Named {
                fn name(): string { return "named"; }
            }

            extend Slice<int> :: Tagged {
                fn tag(): int { return this[0]; }
            }

            fn takes(n: Named): void { println(n.name()); }
            fn shown(d: Debug): void { println(d.debug()); }

            fn main(): void {
                let s: Slice<int> = [1, 2, 3];
                let d: Debug = s;
                println(d.debug());
                shown(s[1..]);
                takes(s);
                let w: Slice<string> = ["a"];
                takes(w);
                let t: Tagged = s;
                println(t.tag().show());
            }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var output = BuildAndRun(dir, "app", "build", "-C", dir);
        Assert.Equal("[1, 2, 3]\n[2, 3]\nnamed\nnamed\n1\n", output);
    }
}
