using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// One level of an optional is taken off where the program takes one, whatever a type parameter is
/// bound to: at <c>T = ?int</c> a <c>?T</c> is a <c>??int</c>, and what stands one level down is
/// itself an optional. The lowering asked "is the binding an optional?" where the question is how
/// many levels it is below the value. Through <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class OptionalLevelRunTests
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

    /// <summary>The three states of a <c>??int</c>, said by a function outside every generic.</summary>
    private const string Head = """
        import std.io { println };

        fn show(v: ?int): string {
            if (v == null) { return "null"; }
            return f"{v}";
        }

        fn three(name: string, a: string, b: string, c: string): void {
            println(f"{name}: {a} {b} {c}");
        }


        """;

    [Theory]
    [InlineData(Lyric5.Toolchain.Profile.Debug)]
    [InlineData(Lyric5.Toolchain.Profile.Release)]
    public void Every_form_that_takes_a_level_off_takes_one_in_a_generic_body(Lyric5.Toolchain.Profile profile)
    {
        Assert.Equal(
            "iflet: absent null 5\nifexpr: absent null 5\nletelse: absent null 5\nwhilelet: absent null 5\n" +
            "match: absent null 5\nnarrow: absent null 5\nforce: absent null 5\ncoalesce: 9 null 5\nassign: 9 null 5\n",
            Output(profile, Head + """
            fn iflet<T>(x: ?T, s: fn(T) -> string): string {
                if (let v = x) { return s(v); }
                return "absent";
            }

            fn ifexpr<T>(x: ?T, s: fn(T) -> string): string {
                return if (let v = x) s(v) else "absent";
            }

            fn letelse<T>(x: ?T, s: fn(T) -> string): string {
                let v = x else { return "absent"; };
                return s(v);
            }

            fn whilelet<T>(x: ?T, s: fn(T) -> string): string {
                var at: ?T = x;
                var out = "absent";
                while (let v = at) {
                    out = s(v);
                    at = null;
                }
                return out;
            }

            fn matched<T>(x: ?T, s: fn(T) -> string): string {
                return match (x) {
                    null => "absent",
                    v => s(v),
                };
            }

            fn narrowed<T>(x: ?T, s: fn(T) -> string): string {
                if (x != null) { return s(x); }
                return "absent";
            }

            fn forced<T>(x: ?T, there: bool, s: fn(T) -> string): string {
                if (!there) { return "absent"; }
                return s(x!);
            }

            fn coalesced<T>(x: ?T, d: T, s: fn(T) -> string): string {
                return s(x ?? d);
            }

            fn assigned<T>(x: ?T, d: T, s: fn(T) -> string): string {
                var at: ?T = x;
                at ??= d;
                return s(at!);
            }

            fn main(): void {
                let none: ?int = null;
                let five: ?int = 5;
                let nine: ?int = 9;
                let absent: ??int = null;
                let empty: ??int = none;
                let full: ??int = five;
                let s = (v: ?int) => show(v);

                three("iflet", iflet<?int>(absent, s), iflet<?int>(empty, s), iflet<?int>(full, s));
                three("ifexpr", ifexpr<?int>(absent, s), ifexpr<?int>(empty, s), ifexpr<?int>(full, s));
                three("letelse", letelse<?int>(absent, s), letelse<?int>(empty, s), letelse<?int>(full, s));
                three("whilelet", whilelet<?int>(absent, s), whilelet<?int>(empty, s), whilelet<?int>(full, s));
                three("match", matched<?int>(absent, s), matched<?int>(empty, s), matched<?int>(full, s));
                three("narrow", narrowed<?int>(absent, s), narrowed<?int>(empty, s), narrowed<?int>(full, s));
                three("force", forced<?int>(absent, false, s), forced<?int>(empty, true, s), forced<?int>(full, true, s));
                three("coalesce", coalesced<?int>(absent, nine, s), coalesced<?int>(empty, nine, s), coalesced<?int>(full, nine, s));
                three("assign", assigned<?int>(absent, nine, s), assigned<?int>(empty, nine, s), assigned<?int>(full, nine, s));
            }
            """));
    }

    /// <summary>Over a written <c>??T</c> a name takes one level, and every other pattern asks
    /// about the value under all of them.</summary>
    [Theory]
    [InlineData(Lyric5.Toolchain.Profile.Debug)]
    [InlineData(Lyric5.Toolchain.Profile.Release)]
    public void A_name_takes_one_level_off_and_every_other_pattern_goes_to_the_value(Lyric5.Toolchain.Profile profile)
    {
        Assert.Equal(
            "iflet: absent null 5\nletelse: absent null 5\nwhilelet: absent null 5\nbound: absent null 5\n" +
            "literal: absent null five\nrange: other other small\neither: other other four-five\n" +
            "colour: absent null red green\ntuple: other other one 2\nstruct: other other 3+4\n" +
            "array: other other 9\npayload: outer null seven 5 empty\n",
            Output(profile, Head + """
            enum Colour { Red, Green, }
            struct Pair { a: int, b: int, }
            enum Wrap { Held(??int), Empty, }

            fn iflet(x: ??int): string { if (let v = x) { return show(v); } return "absent"; }
            fn letelse(x: ??int): string { let v = x else { return "absent"; }; return show(v); }

            fn whilelet(x: ??int): string {
                var at = x;
                var out = "absent";
                while (let v = at) {
                    out = show(v);
                    at = null;
                }
                return out;
            }

            fn bound(x: ??int): string { return match (x) { null => "absent", v => show(v), }; }
            fn literal(x: ??int): string { return match (x) { null => "absent", 5 => "five", v => show(v), }; }
            fn range(x: ??int): string { return match (x) { 0..10 => "small", _ => "other", }; }
            fn either(x: ??int): string { return match (x) { 4 | 5 => "four-five", _ => "other", }; }

            fn colour(x: ??Colour): string {
                return match (x) { .Red => "red", null => "absent", v => if (v == null) "null" else "green", };
            }

            fn pair(x: ??(int, int)): string { return match (x) { (1, b) => f"one {b}", _ => "other", }; }
            fn named(x: ??Pair): string { return match (x) { Pair { a, b } => f"{a}+{b}", _ => "other", }; }
            fn array(x: ??int[]): string { return match (x) { [only] => f"{only}", _ => "other", }; }

            fn payload(w: Wrap): string {
                return match (w) {
                    .Held(7) => "seven",
                    .Held(v) => if (v == null) "outer" else show(v),
                    .Empty => "empty",
                };
            }

            fn main(): void {
                let none: ?int = null;
                let five: ?int = 5;
                let absent: ??int = null;
                let empty: ??int = none;
                let full: ??int = five;
                three("iflet", iflet(absent), iflet(empty), iflet(full));
                three("letelse", letelse(absent), letelse(empty), letelse(full));
                three("whilelet", whilelet(absent), whilelet(empty), whilelet(full));
                three("bound", bound(absent), bound(empty), bound(full));
                three("literal", literal(absent), literal(empty), literal(full));
                three("range", range(absent), range(empty), range(full));
                three("either", either(absent), either(empty), either(full));

                let noColour: ?Colour = null;
                let red: ?Colour = Colour.Red;
                let green: ?Colour = Colour.Green;
                println(f"colour: {colour(null)} {colour(noColour)} {colour(red)} {colour(green)}");
                let noPair: ?(int, int) = null;
                let onePair: ?(int, int) = (1, 2);
                three("tuple", pair(null), pair(noPair), pair(onePair));
                let noNamed: ?Pair = null;
                let oneNamed: ?Pair = Pair { a = 3, b = 4 };
                three("struct", named(null), named(noNamed), named(oneNamed));
                let noArray: ?int[] = null;
                let oneArray: ?int[] = [9];
                three("array", array(null), array(noArray), array(oneArray));
                let seven: ?int = 7;
                println(f"payload: {payload(Wrap.Held(absent))} {payload(Wrap.Held(empty))} {payload(Wrap.Held(seven))} {payload(Wrap.Held(five))} {payload(Wrap.Empty)}");
            }
            """));
    }

    /// <summary>A one-word optional — a string, an object — and a struct have forms of their own in
    /// memory; the level is taken off each.</summary>
    [Theory]
    [InlineData(Lyric5.Toolchain.Profile.Debug)]
    [InlineData(Lyric5.Toolchain.Profile.Release)]
    public void A_level_is_taken_off_whatever_the_optional_below_holds(Lyric5.Toolchain.Profile profile)
    {
        Assert.Equal("null hi\nnull node\nnull 7\n5\n", Output(profile, Head + """
            class Node { name: string, }

            struct Pair { a: int, }

            fn take<T>(x: ?T, s: fn(T) -> string): string {
                if (let v = x) { return s(v); }
                return "absent";
            }

            fn main(): void {
                let text = (v: ?string) => if (v == null) "null" else v;
                let node = (v: ?Node) => if (v == null) "null" else v.name;
                let pair = (v: ?Pair) => if (v == null) "null" else f"{v.a}";
                let noText: ?string = null;
                let noNode: ?Node = null;
                let noPair: ?Pair = null;
                let someText: ?string = "hi";
                let someNode: ?Node = Node { name = "node" };
                let somePair: ?Pair = Pair { a = 7 };
                println(f"{take<?string>(noText, text)} {take<?string>(someText, text)}");
                let t: ??string = noText;
                let n: ??Node = noNode;
                let p: ??Pair = noPair;
                println(f"{take<?string>(t, text)} {take<?Node>(someNode, node)}");
                println(f"{take<?Node>(n, node)} {take<?Pair>(somePair, pair)}");

                let five: ?int = 5;
                let two: ??int = five;
                let deep: ???int = two;
                println(take(deep, (v: ??int) => if (v == null) "absent" else show(v)));
            }
            """));
    }

    /// <summary>A member of type <c>T</c> behind <c>?.</c> is a <c>?T</c>, which at <c>T = ?int</c>
    /// keeps "no receiver" apart from "a null in it"; written as a <c>?int</c> it flattens. A field
    /// of a generic type behind <c>?.</c> was no program at all (LYR-ICE0002).</summary>
    [Theory]
    [InlineData(Lyric5.Toolchain.Profile.Debug)]
    [InlineData(Lyric5.Toolchain.Profile.Release)]
    public void A_member_behind_a_chain_is_wrapped_by_its_levels(Lyric5.Toolchain.Profile profile)
    {
        Assert.Equal(
            "field: absent null 5\ncall: absent null 5\nmaybe: absent null 5\n" +
            "flat: 1 null 1\nflat: null null null\ntuple: 4 7\n",
            Output(profile, Head + """
            struct Holder<T> {
                v: T,
                fn get(): T { return this.v; }
                fn maybe(): ?T { return this.v; }
            }

            class Shared<T> { v: T, }

            struct Pair { a: int, b: int, }

            fn field<T>(b: ?Holder<T>, s: fn(T) -> string): string {
                let got: ?T = b?.v;
                if (got == null) { return "absent"; }
                return s(got);
            }

            fn call<T>(b: ?Holder<T>, s: fn(T) -> string): string {
                let got: ?T = b?.get();
                if (got == null) { return "absent"; }
                return s(got);
            }

            fn callOptional<T>(b: ?Holder<T>, s: fn(T) -> string): string {
                let got: ?T = b?.maybe();
                if (got == null) { return "absent"; }
                return s(got);
            }

            fn main(): void {
                let none: ?int = null;
                let five: ?int = 5;
                let s = (v: ?int) => show(v);
                let noBox: ?Holder<?int> = null;
                let emptyBox: ?Holder<?int> = Holder<?int> { v = none };
                let fullBox: ?Holder<?int> = Holder<?int> { v = five };
                three("field", field<?int>(noBox, s), field<?int>(emptyBox, s), field<?int>(fullBox, s));
                three("call", call<?int>(noBox, s), call<?int>(emptyBox, s), call<?int>(fullBox, s));
                three("maybe", callOptional<?int>(noBox, s), callOptional<?int>(emptyBox, s), callOptional<?int>(fullBox, s));

                let h: ?Holder<int> = Holder<int> { v = 1 };
                let c: ?Shared<int> = Shared<int> { v = 1 };
                let no: ?Holder<int> = null;
                three("flat", show(h?.v), show(no?.v), show(c?.v));
                three("flat", show(emptyBox?.v), show(emptyBox?.get()), show(noBox?.v));

                let t: ?(low: int, high: int) = (3, 4);
                let p: ?Pair = Pair { a = 7, b = 8 };
                println(f"tuple: {show(t?.high)} {show(p?.a)}");
            }
            """));
    }
}
