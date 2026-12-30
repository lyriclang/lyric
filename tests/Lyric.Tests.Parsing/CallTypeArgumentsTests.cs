using Lyric.AST;
using Lyric.Core;
using Lyric.Parsing;
using Xunit;

namespace Lyric.Tests.Parsing;

/// <summary>
/// A call's type arguments closed by '>>' (sweep after M10, open point 148): the lexer reads
/// <c>>></c> as one token, and the lookahead that tells type arguments from a comparison counted
/// only single closes, so <c>read&lt;List&lt;int&gt;&gt;()</c> was a chained comparison
/// (<c>LYR-PAR0059</c>) where <c>read&lt;List&lt;int&gt; &gt;()</c> parsed. A type annotation
/// split the token already.
/// </summary>
public class CallTypeArgumentsTests
{
    private static Expr Parse(string source)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        var expr = new Parser(sm, sm.AddVirtual("test.lyr", source), de).ParseExpression();
        Assert.False(de.HasErrors, string.Join("; ", de.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        return expr;
    }

    [Fact]
    public void A_double_close_ends_a_calls_type_arguments()
    {
        var call = Assert.IsType<CallExpr>(Parse("read<List<int>>(text)"));
        var outer = Assert.IsType<NamedType>(Assert.Single(call.TypeArguments!));
        Assert.Single(outer.TypeArguments);
        Assert.Single(call.Arguments);
    }

    [Fact]
    public void A_double_close_ends_a_method_calls_type_arguments()
    {
        var call = Assert.IsType<CallExpr>(Parse("v.read<List<int>>()"));
        Assert.Single(call.TypeArguments!);
        Assert.Empty(call.Arguments);
    }

    [Fact]
    public void A_shift_after_a_comparison_stays_one()
    {
        // 'a < b >> c' holds no call: the '<' is a comparison, the '>>' a shift
        var cmp = Assert.IsType<BinaryExpr>(Parse("a < b >> c"));
        Assert.IsType<BinaryExpr>(cmp.Right);
    }

    [Theory]
    [InlineData("List<Slice<mut int>>.new()")]
    [InlineData("Box<Slice<mut int>> { v = r }")]
    [InlineData("make<Slice<mut int>>(r)")]
    [InlineData("make<(Slice<mut int>, Slice<mut Slice<mut int>>)>()")]
    public void A_writing_view_stands_in_an_expressions_type_arguments(string source) => Parse(source);

    // '??T' is two prefixes (spec 02 §3): the lexer reads one token, and the lookaheads that tell
    // a type from an expression passed over '?' only.

    [Fact]
    public void A_type_argument_may_be_an_optional_of_an_optional()
    {
        var call = Assert.IsType<CallExpr>(Parse("take<??int>(x)"));
        var outer = Assert.IsType<NullableType>(Assert.Single(call.TypeArguments!));
        Assert.IsType<NullableType>(outer.Inner);
        Assert.Single(Assert.IsType<CallExpr>(Parse("v.read<Map<string, ??int>>()")).TypeArguments!);
        Parse("List<??int>.new()");
        Parse("Holder<??int> { v = x }");
    }

    [Fact]
    public void A_lambda_may_return_an_optional_of_an_optional() =>
        Assert.IsType<LambdaExpr>(Parse("(x: int): ??int => x"));

    [Theory]
    [InlineData("take< ??int >(x)")]
    [InlineData("take<? ?int>(x)")]
    [InlineData("take<?? int> (x)")]
    [InlineData("take<??int[]>(x)")]
    public void Spaces_do_not_change_what_a_type_argument_is(string source) =>
        Assert.Single(Assert.IsType<CallExpr>(Parse(source)).TypeArguments!);

    [Theory]
    [InlineData("a < b ?? c > d")]
    [InlineData("a < b ?? c > (d)")]
    [InlineData("a < (b) ?? c > (d)")]
    [InlineData("a < b[0] ?? c > (d)")]
    public void A_coalesce_behind_a_comparison_stays_one(string source) =>
        // behind a name, a ')' or a ']' the '??' is the operator
        Assert.Equal(BinaryOp.Coalesce, Assert.IsType<BinaryExpr>(Parse(source)).Operator);

    // 02 §7 rule 1: tokens a type may hold, closed and followed by '(', are type arguments —
    // an inline array's length among them.

    [Theory]
    [InlineData("read<int[4]>()")]
    [InlineData("read<int[4][2]>()")]
    [InlineData("read<List<int>[4]>()")]
    [InlineData("v.read<(int, int)[2]>()")]
    [InlineData("List<int[4]>.new()")]
    public void A_type_argument_may_be_an_inline_array(string source) =>
        Assert.IsType<CallExpr>(Parse(source));

    // An array length of nothing is no type; where it stands in a call's type arguments, the
    // text may have been meant as two comparisons.

    private static Diagnostic Refused(string source)
    {
        var sm = new SourceManager();
        var de = new DiagnosticEngine(sm);
        new Parser(sm, sm.AddVirtual("test.lyr", source), de).ParseExpression();
        return Assert.Single(de.Diagnostics);
    }

    [Theory]
    [InlineData("f(a < b[0], c > (d))", "(a < b[0])")]
    [InlineData("f(s.v < s.limit[0], c > (d))", "(s.v < s.limit[0])")]
    public void A_comparison_with_an_element_zero_is_offered_its_parentheses(string source, string parenthesized)
    {
        var refused = Refused(source);
        Assert.Equal("LYR-PAR0043", refused.Code);
        var fix = refused.Notes!.Select(n => n.Fix).OfType<Replacement>().Single();
        Assert.Equal(parenthesized, fix.Text);
        Parse(source.Remove(fix.Span.Start, fix.Span.End - fix.Span.Start).Insert(fix.Span.Start, fix.Text));
    }

    // Type arguments close balanced (02 §7 rule 1): a ')' or ']' that opened before the '<'
    // makes it the comparison.

    [Theory]
    [InlineData("f((a < b), c > (d))")]
    [InlineData("f((a < b[0]), c > (d))")]
    [InlineData("f(xs[a < b], c > (d))")]
    [InlineData("f((a < b), (c > d).x)")]
    public void A_parenthesized_comparison_is_no_type_argument_list(string source)
    {
        var call = Assert.IsType<CallExpr>(Parse(source));
        Assert.Null(call.TypeArguments);
        Assert.Equal(2, call.Arguments.Length);
    }

    [Fact]
    public void Behind_an_operator_no_edit_is_offered() =>
        Assert.Null(Assert.Single(Refused("f(x + a < b[0], c > (d))").Notes!).Fix);

    [Fact]
    public void A_length_of_zero_in_a_type_argument_is_told_how_it_was_read()
    {
        var note = Assert.Single(Refused("read<int[0]>()").Notes!);
        Assert.Contains("read as the type arguments of a call", note.Message);
        Assert.Null(note.Fix);
    }
}
