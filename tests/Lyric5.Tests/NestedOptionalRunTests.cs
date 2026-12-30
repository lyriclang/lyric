using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// An optional of an optional at run time: it compares level by level, as a tuple or an array
/// below an optional does, and '??T' is written wherever a type argument is. Through <c>Main</c>,
/// so in the console collection.
/// </summary>
[Collection("console")]
public class NestedOptionalRunTests
{
    private static string Output(Lyric5.Toolchain.Profile profile, string main)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var release = profile == Lyric5.Toolchain.Profile.Release;
        var (exit, _, error) = Run("build", "-C", dir, "--profile", release ? "release" : "debug");
        Assert.True(exit == 0, error);
        var host = Lyric5.Toolchain.Target.Host;
        var exe = Path.Combine(dir, "out", release ? "release" : "debug", host.Triple, "app" + host.ExecutableSuffix);
        var ran = Lyric5.Toolchain.ProcessRunner.Run(exe, [], TimeSpan.FromMinutes(1));
        Assert.True(ran.ExitCode == 0, ran.Stderr);
        return ran.Stdout.Replace("\r\n", "\n");
    }

    /// <summary>Equality goes through the levels, and <c>??T</c> is written wherever a type
    /// argument is.</summary>
    [Theory]
    [InlineData(Lyric5.Toolchain.Profile.Debug)]
    [InlineData(Lyric5.Toolchain.Profile.Release)]
    public void A_nested_optional_compares_and_is_a_type_argument(Lyric5.Toolchain.Profile profile)
    {
        Assert.Equal(
            "true true true\nfalse false false\ntrue false\ntrue true true false false\ntrue false true\n" +
            "true false true false\ntrue false true\ntrue false\nset: 3\nnull 5\n5 absent\n1 1\n",
            Output(profile, """
            import std.io { println };
            import std.collections { List, Map, Set };

            struct Holder<T> {
                v: T,
                fn pick<U>(x: U): U { return x; }
            }

            fn take<T>(x: T): T { return x; }
            fn same<T :: [Equatable]>(a: T, b: T): bool { return a == b; }

            fn show(v: ?int): string {
                if (v == null) { return "null"; }
                return f"{v}";
            }

            fn state(x: ??int): string {
                if (x == null) { return "absent"; }
                return show(x);
            }

            fn main(): void {
                let none: ?int = null;
                let five: ?int = 5;
                let absent: ??int = null;
                let empty: ??int = none;
                let full: ??int = five;

                println(f"{absent == absent} {empty == empty} {full == full}");
                println(f"{absent == empty} {empty == full} {full == absent}");
                println(f"{absent != empty} {full != full}");
                println(f"{full == five} {five == full} {empty == none} {absent == none} {full == none}");
                println(f"{same<??int>(full, full)} {same<??int>(empty, absent)} {same(empty, empty)}");

                let a: ?(int, int) = (1, 2);
                let b: ?(int, int) = (1, 2);
                let c: ?(int, int) = null;
                println(f"{a == b} {a == c} {c == c} {a != b}");
                let xs: ?int[] = [1, 2];
                let ys: ?int[] = [1, 2];
                let no: ?int[] = null;
                println(f"{xs == ys} {xs == no} {no == no}");
                let text: ??string = "a";
                let other: ??string = "b";
                println(f"{text == text} {text == other}");

                let set = Set<??int>.new();
                set.insert(absent);
                set.insert(empty);
                set.insert(full);
                set.insert(full);
                println(f"set: {set.length()}");

                println(f"{state(take<??int>(empty))} {state(take<??int>(full))}");
                let h = Holder<??int> { v = full };
                println(f"{state(h.v)} {state(h.pick<??int>(absent))}");
                let list = List<??int>.new();
                list.push(empty);
                let map = Map<string, ??int>.new();
                map.insert("k", full);
                println(f"{list.length()} {map.length()}");
            }
            """));
    }
}
