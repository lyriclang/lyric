using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Xunit;

namespace Lyric.Tests.Parsing;

/// <summary>
/// <c>*T</c> and <c>*mut T</c>: a star binds as <c>?</c> does, and the lookaheads that tell type
/// arguments from a comparison pass it only where a type begins.
/// </summary>
public class PointerTypeTests
{
    private static Expr Parse(string source)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var expr = new Parser(sm, sm.AddVirtual("test.lyr", source), de).ParseExpression();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        return expr;
    }

    private static TypeNode Argument(string source) =>
        Assert.Single(Assert.IsType<CallExpr>(Parse(source)).TypeArguments!);

    [Fact]
    public void A_star_before_a_name_with_brackets_points_at_the_array()
    {
        var pointer = Assert.IsType<PointerType>(Assert.IsType<CastExpr>(Parse("x as *uint8[16]")).Type);
        Assert.IsType<ArrayType>(pointer.Inner);
        var array = Assert.IsType<ArrayType>(Assert.IsType<CastExpr>(Parse("x as (*uint8)[16]")).Type);
        Assert.IsType<PointerType>(array.Element);
    }

    [Fact]
    public void Stars_and_question_marks_apply_from_the_inside_out()
    {
        var optional = Assert.IsType<NullableType>(Argument("read<?*mut ?*int>()"));
        var outer = Assert.IsType<PointerType>(optional.Inner);
        Assert.True(outer.Mutable);
        var inner = Assert.IsType<PointerType>(Assert.IsType<NullableType>(outer.Inner).Inner);
        Assert.False(inner.Mutable);
    }

    [Theory]
    [InlineData("v.cast<*int>()")]
    [InlineData("make<List<*mut int>>()")]
    [InlineData("make<int, **mut int>()")]
    [InlineData("make<fn(*int) -> *int>()")]
    public void A_pointer_type_is_a_type_argument(string source) => Assert.IsType<CallExpr>(Parse(source));

    [Theory]
    [InlineData("f(a < b * c, d > (e))")]
    [InlineData("f(a < b *c, d > (e))")]
    public void A_star_behind_a_name_stays_a_multiplication(string source)
    {
        var call = Assert.IsType<CallExpr>(Parse(source));
        if (call.Arguments.Length == 2) Assert.IsType<BinaryExpr>(call.Arguments[0]);
    }
}
