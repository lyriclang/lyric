using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>Operators of a type generic over a value, <c>const N: int</c>, built and run.</summary>
[Collection("console")]
public sealed class ConstParameterOperatorRunTests
{
    [Fact]
    public void The_operators_of_a_value_generic_type_run_at_two_lengths()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.io { println };
            import std.core { Add, Mul };

            struct V<T, const N: int> { a: T, b: T }

            extend<const N: int> V<float32, N> :: Add<V<float32, N>> {
                type Out = V<float32, N>;
                fn add(o: V<float32, N>): V<float32, N> { return V { a = this.a + o.a, b = this.b + o.b }; }
            }
            extend<const N: int> V<float32, N> :: Add<float32> {
                type Out = V<float32, N>;
                fn add(o: float32): V<float32, N> { return V { a = this.a + o, b = this.b + o }; }
            }
            extend<const N: int> float32 :: Add<V<float32, N>> {
                type Out = V<float32, N>;
                fn add(o: V<float32, N>): V<float32, N> { return V { a = this + o.a, b = this + o.b }; }
            }
            extend<const N: int> float32 :: Mul<V<float32, N>> {
                type Out = V<float32, N>;
                fn mul(o: V<float32, N>): V<float32, N> { return V { a = this * o.a, b = this * o.b }; }
            }

            fn all<const N: int>(v: V<float32, N>): void {
                let s: float32 = 10.0;
                println(f"{(v + v).b} {(v + s).b} {(s + v).b} {(2.0 + v).b} {(2.0 * v).b}");
            }

            fn main(): void {
                let v: V<float32, 4> = V { a = 1.0, b = 2.0 };
                let s: float32 = 10.0;
                println(f"{(v + v).b} {(v + s).b} {(s + v).b} {(2.0 + v).b} {(2.0 * v).b}");
                all(v);
                let w: V<float32, 8> = V { a = 3.0, b = 4.0 };
                all(w);
            }
            """));

        Assert.Equal("4.0 12.0 12.0 4.0 4.0\n4.0 12.0 12.0 4.0 4.0\n8.0 14.0 14.0 6.0 8.0\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
