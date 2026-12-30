using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>typeIdOf</c> of a value behind an interface and <c>typeId</c> of its type are one identity,
/// and two types never share one — the shapes whose representation the lowering shares among
/// types included: a function with and without <c>throws</c>, and what holds one. Through
/// <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class TypeIdTests
{
    [Fact]
    public void A_value_behind_an_interface_has_the_identity_of_its_type()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.meta { TypeId, typeId, typeIdOf };
            import std.collections { Map };

            interface Tag {}
            extend<T> T :: [Tag] {}

            struct P { x: int, }
            class C {}
            class G<T> { }
            enum E { A, }

            fn same<T>(v: Tag): bool { return typeIdOf(v) == typeId<T>(); }

            fn main(): void {
                println(f"{same<P>(P { x = 1 })} {same<C>(C {})} {same<G<int>>(G<int> {})} {same<E>(E.A)}");
                println(f"{same<int8>(1 as int8)} {same<int16>(1 as int16)} {same<int32>(1 as int32)} {same<int>(1)} {same<uint8>(1 as uint8)} {same<uint64>(1 as uint64)}");
                println(f"{same<float32>(1.0 as float32)} {same<float>(1.0)} {same<bool>(true)} {same<char>('c')} {same<string>("s")}");
                let xs: int[] = [1];
                let os: (?int)[] = [1, null];
                let t: (a: int, b: string) = (1, "s");
                let o: ?int = 3;
                let f: fn() -> int = () => 1;
                let g: fn() -> int throws = () => 1;
                let fs: (fn() -> int)[] = [f];
                let gs: (fn() -> int throws)[] = [g];
                println(f"{same<int[]>(xs)} {same<(?int)[]>(os)} {same<(int, string)>(t)} {same<?int>(o)}");
                println(f"{same<fn() -> int>(f)} {same<fn() -> int throws>(g)} {same<(fn() -> int)[]>(fs)} {same<(fn() -> int throws)[]>(gs)}");
                let tf: (fn() -> int, int) = (f, 1);
                let tg: (fn() -> int throws, int) = (g, 1);
                println(f"{same<(fn() -> int, int)>(tf)} {same<(fn() -> int throws, int)>(tg)}");

                println(f"{same<int>(1 as int8)} {same<fn() -> int>(g)} {same<(fn() -> int)[]>(gs)} {same<(fn() -> int, int)>(tg)} {same<G<string>>(G<int> {})}");
                var seen = Map<TypeId, int>.new();
                seen[typeId<int>()] = 1;
                seen[typeId<string>()] = 2;
                let a: Tag = 5;
                let b: Tag = "x";
                println(f"{seen[typeIdOf(a)]!} {seen[typeIdOf(b)]!} {comptime typeId<int>() == typeId<int>()} {comptime typeId<int>() == typeId<P>()}");
            }
            """));
        Assert.Equal(
            """
            true true true true
            true true true true true true
            true true true true true
            true true true true
            true true true true
            true true
            false false false false false
            1 2 true false

            """.ReplaceLineEndings("\n"),
            BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
