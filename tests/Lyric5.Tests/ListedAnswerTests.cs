using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>Out = W</c> in a conformance list answers the associated type (05 §8 rule 3); a <c>type</c>
/// beside it that says another is refused.
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class ListedAnswerTests
{
    private static (int Exit, string Error) Build(string source)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", "import std.core { Add, Mul };\n" + source));
        var (exit, _, error) = Run("build", "-C", dir);
        return (exit, error);
    }

    [Fact]
    public void A_list_answers_for_a_type_a_block_and_a_scalar()
    {
        var (exit, error) = Build("""
            struct W { y: int, }
            struct V :: Add<Out = W> { x: int, fn add(o: V): W { return W { y = this.x + o.x }; } }
            struct U :: Mul<U, Out = Self> { x: int, fn mul(o: U): U { return o; } }
            struct G<T> :: Add<Out = G<T>> { v: int, fn add(o: G<T>): G<T> { return o; } }
            struct E { x: int, }
            extend E :: [Add<Out = W>] { type Out = W; fn add(o: E): W { return W { y = o.x }; } }
            extend int :: [Mul<W, Out = W>] { fn mul(o: W): W { return o; } }
            fn sum<T :: Add>(a: T): T.Out { return a + a; }
            fn main(): void {
                let w: W = V { x = 1 } + V { x = 2 };
                let u: U = U { x = 2 } * U { x = 3 };
                let g: G<bool> = G<bool> { v = 1 } + G<bool> { v = 1 };
                let e: W = E { x = 4 } + E { x = 4 };
                let m: W = 3 * e;
                let s: W = sum(V { x = 5 });
            }
            """);
        Assert.True(exit == 0, error);
    }

    [Theory]
    [InlineData("struct V :: Add<Out = W> { x: int, type Out = V; fn add(o: V): V { return o; } }")]
    [InlineData("struct V { x: int, }\nextend V :: [Add<Out = W>] { type Out = V; fn add(o: V): V { return o; } }")]
    [InlineData("struct V { x: int, }\nextend<T :: Add> V :: [Mul<T, Out = W>] { type Out = V; fn mul(o: T): V { return this; } }")]
    public void A_type_that_says_another_answer_is_refused(string declaration)
    {
        var (exit, error) = Build("struct W { y: int, }\n" + declaration + "\nfn main(): void { }\n");
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-SEM0042", error);
        Assert.Contains("'type Out' says 'V', and the list fixes it to 'W'", error);
    }

    [Fact]
    public void A_name_the_interface_does_not_declare_is_one_error()
    {
        var (exit, error) = Build("""
            struct V :: Add<Nope = int> { x: int, fn add(o: V): V { return o; } }
            fn main(): void { }
            """);
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-SEM0128", error);
        Assert.DoesNotContain("LYR-SEM0042", error);
        Assert.DoesNotContain("LYR-SEM0133", error);
    }
}
