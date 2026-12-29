using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A bare <c>:: Mul</c> is <c>Mul&lt;Self&gt;</c> where the tables are built too. A type with a second
/// conformance to the interface has them built row by row, and the bare one was read with no
/// <c>Self</c> (<c>LYR-ICE0002</c>).
///
/// <para>Through <c>Main</c>, so in the console collection.</para>
/// </summary>
[Collection("console")]
public class BareOperatorSelfTests
{
    [Theory]
    [InlineData("Add", "add", "+", "float32", "2.0")]
    [InlineData("Sub", "sub", "-", "float32", "2.0")]
    [InlineData("Mul", "mul", "*", "float32", "2.0")]
    [InlineData("Div", "div", "/", "float32", "2.0")]
    [InlineData("Rem", "rem", "%", "float32", "2.0")]
    [InlineData("Add", "add", "+", "int", "2")]
    [InlineData("Sub", "sub", "-", "int", "2")]
    [InlineData("Mul", "mul", "*", "int", "2")]
    [InlineData("Div", "div", "/", "int", "2")]
    [InlineData("Rem", "rem", "%", "int", "2")]
    public void A_bare_operator_beside_a_second_conformance_builds(string iface, string method, string op, string scalar, string literal)
    {
        var main = $$"""
            import std.core { {{iface}} };

            struct V { x: float32, }
            struct Q :: {{iface}} { w: float32, fn {{method}}(rhs: Q): Q { return rhs; } }
            extend Q :: [{{iface}}<V>] { type Out = V; fn {{method}}(v: V): V { return v; } }
            extend {{scalar}} :: [{{iface}}<V>] { type Out = V; fn {{method}}(v: V): V { return v; } }

            fn twice<T :: {{iface}}<{{scalar}}, Out = T>>(a: T): T { return a {{op}} {{literal}}; }

            fn main(): void { let _ = twice(3 as {{scalar}}); }
            """;
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", main));
        var (exit, _, error) = Run("build", "-C", dir);
        Assert.True(exit == 0, error);
    }
}
