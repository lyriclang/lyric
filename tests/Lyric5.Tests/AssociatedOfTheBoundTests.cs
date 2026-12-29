using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>T.Out</c> is the answer of the conformance the constraint names, whichever block was written
/// first (05 §8 rule 4).
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class AssociatedOfTheBoundTests
{
    private const string Types = """
        import std.core { Mul };

        pub struct Meters { pub n: float, }
        pub struct Area { pub n: float, }

        """;

    private const string Square = "extend Meters :: [Mul<Meters>] { type Out = Area; fn mul(o: Meters): Area { return Area { n = this.n * o.n }; } }\n";
    private const string Scale = "extend Meters :: [Mul<float>] { type Out = Meters; fn mul(s: float): Meters { return Meters { n = this.n * s }; } }\n";

    private static (int Exit, string Error) Build(params (string, string)[] files)
    {
        var dir = Package([("lyric.toml", AppManifest), .. files]);
        var (exit, _, error) = Run("build", "-C", dir);
        return (exit, error);
    }

    [Theory]
    [InlineData(Square + Scale)]
    [InlineData(Scale + Square)]
    public void The_bound_picks_the_answer_in_either_order_of_the_blocks(string blocks)
    {
        var (exit, error) = Build(("src/main.lyr", Types + blocks + """
            fn twice<T :: Mul<float>>(a: T): T.Out { return a * 2.0; }
            fn area<T :: Mul<T>>(a: T): T.Out { let r: T.Out = a * a; return r; }
            fn main(): void {
                let d: Meters = twice(Meters { n = 3.0 });
                let s: Area = area(d);
            }
            """));
        Assert.True(exit == 0, error);
    }

    [Theory]
    [InlineData(Square + Scale)]
    [InlineData(Scale + Square)]
    public void The_bound_picks_the_answer_across_modules(string blocks)
    {
        var (exit, error) = Build(("src/units.lyr", Types + blocks + """
            pub fn twice<T :: Mul<float>>(a: T): T.Out { return a * 2.0; }
            """), ("src/main.lyr", """
            import app.units { Meters, twice };
            fn main(): void { let d: Meters = twice(Meters { n = 3.0 }); }
            """));
        Assert.True(exit == 0, error);
    }

    [Fact]
    public void The_bound_picks_the_answer_of_a_generic_type()
    {
        var (exit, error) = Build(("src/main.lyr", """
            import std.core { Mul };
            struct Box<T> { v: T, }
            struct Sq { n: float, }
            extend<T> Box<T> :: [Mul<Box<T>>] { type Out = Sq; fn mul(o: Box<T>): Sq { return Sq { n = 1.0 }; } }
            extend<T> Box<T> :: [Mul<float>] { type Out = Box<T>; fn mul(s: float): Box<T> { return this; } }
            fn twice<B :: Mul<float>>(a: B): B.Out { return a * 2.0; }
            fn main(): void { let d: Box<int> = twice(Box<int> { v = 3 }); }
            """));
        Assert.True(exit == 0, error);
    }

    [Fact]
    public void Two_bounds_of_one_interface_call_each_its_own_block()
    {
        var (exit, error) = Build(("src/main.lyr", Types + Square + Scale + """
            fn both<T :: Mul<float, Out = T> & Mul<T>>(a: T): T { let _ = a * a; return a * 2.0; }
            fn main(): void { let d: Meters = both(Meters { n = 3.0 }); }
            """));
        Assert.True(exit == 0, error);
    }

    [Fact]
    public void Two_bounds_of_one_interface_leave_the_path_ambiguous()
    {
        var (exit, error) = Build(("src/main.lyr", Types + Square + Scale + """
            fn twice<T :: Mul<float> & Mul<T>>(a: T): T.Out { return a * 2.0; }
            fn main(): void { }
            """));
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-SEM0128", error);
        Assert.Contains("'T.Out' is ambiguous", error);
    }

    /// <summary>The bound's argument may hold a parameter of its own anywhere: the lowering binds
    /// it wherever it stands.</summary>
    [Theory]
    [InlineData("U", "Slice<U>", "Slice<float>", "view")]
    [InlineData("U", "fn(U) -> U", "fn(float) -> float", "(x: float) => x")]
    [InlineData("const N: int", "float[N]", "float[2]", "pair")]
    public void The_bound_picks_the_answer_with_a_parameter_inside_its_argument(
        string parameter, string open, string closed, string argument)
    {
        var (exit, error) = Build(("src/main.lyr", $$"""
            import std.core { Mul };
            struct Meters { n: float, }
            extend Meters :: [Mul<Meters>] { type Out = int; fn mul(o: Meters): int { return 0; } }
            extend Meters :: [Mul<{{closed}}>] { type Out = Meters; fn mul(o: {{closed}}): Meters { return this; } }
            fn twice<T :: Mul<{{open}}>, {{parameter}}>(a: T, b: {{open}}): T.Out { return a * b; }
            fn main(): void {
                let view: Slice<float> = [1.0, 2.0];
                let pair: float[2] = [1.0, 2.0];
                let d: Meters = twice(Meters { n = 3.0 }, {{argument}});
            }
            """));
        Assert.True(exit == 0, error);
    }
}
