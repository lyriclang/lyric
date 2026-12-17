using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// A bound a written instance breaks in a field, a payload or an alias is a refusal of the driver:
/// it once ended as <c>LYR-ICE0001</c> once a method that needs the bound was reached. Through
/// <c>Main</c>, so in the console collection.
/// </summary>
[Collection("console")]
public class WrittenBoundRunTests
{
    /// <summary>Each program reaches a method that needs the bound through a field or an alias, and
    /// ends in the refusal of the written instance.</summary>
    [Theory]
    [InlineData("struct H { f: S<X> }", "fn use(h: ?H): bool {\n    if (h == null) { return false; }\n    return h.f.lt(h.f);\n}")]
    [InlineData("class H { var f: S<X>, }", "fn use(h: ?H): bool {\n    if (h == null) { return false; }\n    return h.f.lt(h.f);\n}")]
    [InlineData("enum H { A(S<X>), B }", "fn use(h: ?H): bool { return h == null; }")]
    [InlineData("type H = S<X>;", "fn use(h: ?H): bool {\n    if (h == null) { return false; }\n    return h.lt(h);\n}")]
    public void A_bound_a_field_a_payload_or_an_alias_breaks_ends_in_a_refusal_not_a_failure(string declaration, string use)
    {
        var dir = Package(("lyric.toml", AppManifest), ("src/main.lyr", $$"""
            struct X { v: int }
            struct S<T :: Ordered> {
                a: T,
                fn lt(o: S<T>): bool { return this.a < o.a; }
            }

            {{declaration}}

            {{use}}

            fn main(): int { return if (use(null)) 1 else 0; }
            """));
        var (exit, _, error) = Run("check", "-C", dir);
        Assert.NotEqual(0, exit);
        Assert.Contains("LYR-SEM0028", error);
        Assert.DoesNotContain("LYR-ICE", error);
    }
}
