using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>Operator conformances on a generic type and with a scalar on the left, built and run:
/// the lowering picks the method the checker meant.</summary>
[Collection("console")]
public sealed class OperatorGenericConformanceRunTests
{
    [Fact]
    public void A_generic_type_and_a_scalar_on_the_left_call_the_method_of_the_operands()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { Add };
            import std.io { println };

            struct W<T> { a: T }
            extend<T :: [Add<Out = T>]> W<T> :: [Add<W<T>>] {
                type Out = W<T>;
                fn add(rhs: W<T>): W<T> { return W<T> { a = this.a + rhs.a }; }
            }
            extend<T :: [Add<Out = T>]> W<T> :: [Add<T>] {
                type Out = W<T>;
                fn add(rhs: T): W<T> { return W<T> { a = this.a + rhs }; }
            }
            extend float32 :: [Add<W<float32>>] {
                type Out = W<float32>;
                fn add(rhs: W<float32>): W<float32> { return W<float32> { a = this * 10.0 + rhs.a }; }
            }

            fn twice<T :: [Add<Out = T>]>(x: T): T { return x + x; }
            fn shift<V :: [Add<float32, Out = V>]>(v: V, s: float32): V { return v + s; }
            fn lead<L :: [Add<W<float32>, Out = W<float32>>]>(l: L, v: W<float32>): W<float32> { return l + v; }

            fn folded(): float32 {
                let v = W<float32> { a = 1.0 };
                return (2.0 + (v + v) + 0.5).a;
            }

            fn main(): void {
                let v = W<float32> { a = 1.0 };
                let s: float32 = 2.0;
                var u = v + v;
                u += s;
                u += 1.0;
                println(f"{u.a} {(v + s).a} {(s + v).a} {(2.0 + v).a}");
                println(f"{twice(v).a} {twice(s)} {shift(v, s).a} {lead(s, v).a}");
                let w = W<W<float32>> { a = v };
                println(f"{(w + w).a.a} {(w + v).a.a}");
                let c: float32 = comptime folded();
                println(f"{c} {folded()}");
            }
            """));

        Assert.Equal("5.0 3.0 21.0 21.0\n2.0 4.0 3.0 21.0\n2.0 2.0\n22.5 22.5\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_generic_type_lists_its_operators_at_itself()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { Add, Sub, Mul, Div, Rem, Neg, BitAnd, BitOr, BitXor, Shl, Shr };
            import std.io { println };

            struct N<T :: Add<Out = T> & Sub<Out = T> & Mul<Out = T>> :: Add<N<T>> & Add<T> & Sub<N<T>> & Mul<N<T>> & Mul<T> & Neg {
                a: T,
                b: T,
                type Out = N<T>;
                fn add(rhs: N<T>): N<T> { return N<T> { a = this.a + rhs.a, b = this.b + rhs.b }; }
                fn add(rhs: T): N<T> { return N<T> { a = this.a + rhs, b = this.b + rhs }; }
                fn sub(rhs: N<T>): N<T> { return N<T> { a = this.a - rhs.a, b = this.b - rhs.b }; }
                fn mul(rhs: N<T>): N<T> { return N<T> { a = this.a * rhs.a, b = this.b * rhs.b }; }
                fn mul(rhs: T): N<T> { return N<T> { a = this.a * rhs, b = this.b * rhs }; }
                fn neg(): N<T> { return N<T> { a = this.b, b = this.a }; }
            }

            struct B<T> { bits: T }
            extend<T :: BitAnd<Out = T> & BitOr<Out = T> & BitXor<Out = T> & Shl<T, Out = T> & Shr<T, Out = T> & Div<Out = T> & Rem<Out = T>>
                    B<T> :: BitAnd<T> & BitOr<T> & BitXor<T> & Shl<T> & Shr<T> & Div<T> & Rem<T> {
                type Out = B<T>;
                fn bitAnd(rhs: T): B<T> { return B<T> { bits = this.bits & rhs }; }
                fn bitOr(rhs: T): B<T> { return B<T> { bits = this.bits | rhs }; }
                fn bitXor(rhs: T): B<T> { return B<T> { bits = this.bits ^ rhs }; }
                fn shl(rhs: T): B<T> { return B<T> { bits = this.bits << rhs }; }
                fn shr(rhs: T): B<T> { return B<T> { bits = this.bits >> rhs }; }
                fn div(rhs: T): B<T> { return B<T> { bits = this.bits / rhs }; }
                fn rem(rhs: T): B<T> { return B<T> { bits = this.bits % rhs }; }
            }

            fn main(): void {
                var v = N<int> { a = 1, b = 2 };
                let w = v + v - v;
                v += w;
                v *= 3;
                v -= N<int> { a = 1, b = 1 };
                v *= v;
                v += 1;
                let n = -v;
                println(f"{w.a} {w.b} {v.a} {v.b} {n.a} {n.b}");

                var x = B<int> { bits = 12 };
                x = (x & 10) | 1;
                x ^= 3;
                x <<= 3;
                x >>= 1;
                x /= 5;
                x %= 4;
                println(f"{x.bits}");
            }
            """));

        Assert.Equal("1 2 26 122 122 26\n0\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    [Fact]
    public void A_scalars_open_block_is_bound_by_the_operand()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { Mul };
            import std.io { println };

            struct W<T> { a: T }
            extend<T :: [Mul<float32, Out = T>]> float32 :: [Mul<W<T>>] {
                type Out = W<T>;
                fn mul(rhs: W<T>): W<T> { return W<T> { a = rhs.a * this }; }
            }

            fn lead<L :: [Mul<W<float32>, Out = W<float32>>]>(l: L, v: W<float32>): W<float32> { return l * v; }
            fn any<E :: [Mul<float32, Out = E>]>(s: float32, v: W<E>): W<E> { return s * v; }

            fn folded(): float32 {
                let v = W<float32> { a = 3.0 };
                return (2.0 * v).a;
            }

            fn main(): void {
                let v = W<float32> { a = 3.0 };
                let s: float32 = 4.0;
                println(f"{(s * v).a} {(2.0 * v).a} {s * s} {lead(s, v).a} {any(5.0, v).a}");
                let c: float32 = comptime folded();
                println(f"{c} {folded()}");
            }
            """));

        Assert.Equal("12.0 6.0 16.0 12.0 15.0\n6.0 6.0\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }

    // a type's own list serves two operands, a block a third: a bound says which one it means
    [Fact]
    public void A_bound_calls_the_method_of_its_operand_among_the_own_list_and_a_block()
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", """
            import std.core { Add };
            import std.io { println };

            struct V :: Add<int> & Add<string> {
                n: int,
                type Out = V;
                fn add(rhs: int): V { return V { n = this.n + rhs }; }
                fn add(rhs: string): V { return V { n = this.n * 100 + rhs.length() }; }
            }

            struct U :: Add<int> & Add<string> {
                n: int,
                type Out = U;
                fn add(rhs: int): U { return U { n = this.n + rhs }; }
                fn add(rhs: string): U { return U { n = this.n * 100 + rhs.length() }; }
            }
            extend U :: [Add<bool>] {
                type Out = U;
                fn add(rhs: bool): U { return U { n = -this.n }; }
            }

            fn byInt<T :: [Add<int, Out = T>]>(a: T): T { return a + 1; }
            fn byText<T :: [Add<string, Out = T>]>(a: T): T { return a + "xy"; }
            fn byFlag<T :: [Add<bool, Out = T>]>(a: T): T { return a + true; }

            fn main(): void {
                let v = V { n = 1 };
                let u = U { n = 2 };
                println(f"{byInt(v).n} {byText(v).n}");
                println(f"{byInt(u).n} {byText(u).n} {byFlag(u).n}");
                println(f"{(v + 1).n} {(v + "xy").n} {(u + 1).n} {(u + "xy").n} {(u + true).n}");
            }
            """));

        Assert.Equal("2 102\n3 202 -2\n2 102 3 202 -2\n", BuildAndRun(dir, "app", "build", "-C", dir));
    }
}
