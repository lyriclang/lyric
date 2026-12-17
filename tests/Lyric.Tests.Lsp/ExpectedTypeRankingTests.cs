using System.Text.RegularExpressions;
using Lyric.Lsp.Analysis;
using Lyric.Lsp.Protocol;

namespace Lyric.Tests.Lsp;

/// <summary>
/// Completion puts the names whose type the position expects ahead of the others: values of
/// exactly that type, then values accepted for it, then names whose call gives one, then the rest
/// in the order the list always had. Nothing is dropped.
///
/// <para>The cursor is marked with <c>$</c>. A case names the labels that stand first, in order, and
/// labels that must come after them; the order is the client's, by sort text.</para>
/// </summary>
public sealed partial class ExpectedTypeRankingTests
{
    // recorded before ranking existed: the first twelve of the list at a statement
    private static readonly string[] NoExpectationBaseline =
    [
        "0_apple|Variable|local",
        "0_count|Variable|local",
        "2_Box|Struct|main",
        "2_Canvas|Struct|main",
        "2_Holder|Struct|main",
        "2_Named|Interface|main",
        "2_Pad|Class|main",
        "2_Shape|Enum|main",
        "2_Size|Struct|main",
        "2_Tag|Struct|main",
        "2_area|Function|main",
        "2_limit|Constant|main",
    ];

    private const string Head = """
        struct Size { w: int, h: int, }
        struct Box { size: Size, tag: string, fn resized(): Size { return this.size; } }
        struct Holder<T> { item: T, age: int, }
        struct Canvas { n: int, fn put(s: Size): int { return this.n; } }
        class Pad { var w: int, }
        enum Shape { Rect { w: int, h: int }, Dot, }
        interface Named { fn name(): string; }
        struct Tag :: Named { fn name(): string { return "t"; } }
        let limit: int = 3;
        let origin: Size = Size { w = 0, h = 0 };
        fn area(s: Size): int { return s.w * s.h; }
        fn mk(): Size { return Size { w = 1, h = 2 }; }
        fn put2(s: Size, n: int = 5): int { return n; }
        fn pair<T>(a: T, b: T): T { return a; }

        """;

    private const string Locals = "    let apple = \"a\";\n    let count = 3;\n    let size = Size { w = 1, h = 2 };\n";

    private static string InMain(string body) => Head + "fn main(): void {\n" + Locals + body + "\n}\n";

    private static string Local(string body) => Head + "fn main(): void {\n" + body + "\n}\n";

    private sealed record Case(string Name, string Program, string[] First, string[] Later);

    private static readonly Case[] Table =
    [
        // ---------------------------------------------------------------- calls
        new("an argument", InMain("    let _ = area($);"), ["size"], ["apple", "count"]),
        new("an argument of a method", InMain("    let c = Canvas { n = 1 };\n    let _ = c.put($);"), ["size"], ["apple", "count"]),
        new("an argument after a default", InMain("    let _ = put2(size, $);"), ["count"], ["apple", "size"]),
        new("a named argument", InMain("    let _ = put2(n: $, s: size);"), ["count"], ["apple", "size"]),
        new("a generic parameter whose type is inferred so far", InMain("    let _ = pair(size, $);"), ["size"], ["apple", "count"]),

        // ---------------------------------------------------------------- bindings and results
        new("a typed let", InMain("    let n: int = $;"), ["count"], ["apple", "size"]),
        new("a typed var", InMain("    var n: Size = $;"), ["size"], ["apple", "count"]),
        new("an assignment", InMain("    var n = 0;\n    n = $;"), ["count", "n"], ["apple", "size"]),
        new("a return", Head + "fn pick(apple: string, count: int, size: Size): Size {\n    return $;\n}\n", ["size"], ["apple", "count"]),
        new("the tail of a value block", InMain("    let s: Size = if (true) { let t = 1; $ } else { mk() };"), ["size"], ["apple", "count", "t"]),
        new("an expression lambda with a known result", InMain("    let f: fn(int) -> Size = (n: int) => $;"), ["size"], ["apple", "count"]),
        new("the default of a parameter", Head + "fn dflt(n: int, s: Size = $): int { return n; }\n", ["s", "origin"], ["n", "limit"]),

        // ---------------------------------------------------------------- literals and containers
        new("a field of a struct initializer", InMain("    let b = Size { w = $, h = 2 };"), ["count"], ["apple", "size"]),
        new("a second field of a struct initializer", InMain("    let b = Size { w = 1, h = $ };"), ["count"], ["apple", "size"]),
        new("a field of a class initializer", InMain("    let p = Pad { w = $ };"), ["count"], ["apple", "size"]),
        new("a field of a variant initializer", InMain("    let r = Shape.Rect { w = $, h = 2 };"), ["count"], ["apple", "size"]),
        new("an element of an array", InMain("    let xs: Size[] = [size, $];"), ["size"], ["apple", "count"]),

        // ---------------------------------------------------------------- conditions
        new("the other side of a comparison", InMain("    if (count == $) { }"), ["count"], ["apple", "size"]),
        new("an if condition", Local("    let apple = \"w\";\n    let ok = true;\n    if ($) { }"), ["ok"], ["apple"]),
        new("a while condition", Local("    let apple = \"w\";\n    let ok = true;\n    while ($) { }"), ["ok"], ["apple"]),
        new("a match guard", Local("    let apple = \"w\";\n    let ok = true;\n    let _ = match (1) { n if $ => 1, _ => 2 };"), ["ok"], ["apple"]),

        // ---------------------------------------------------------------- what fits
        new("a value for an optional", Local("    let size = Size { w = 1, h = 2 };\n    let maybe: ?Size = null;\n    let apple = \"w\";\n    let m: ?Size = $;"),
            ["maybe", "size"], ["apple"]),
        new("a conforming type for an interface", Local("    let tag = Tag { };\n    let named: Named = tag;\n    let apple = \"w\";\n    let n: Named = $;"),
            ["named", "tag"], ["apple"]),
        new("a number that widens", Local("    let small: int8 = 1;\n    let mid: int32 = 2;\n    let big: int64 = 3;\n    let fl: float = 1.5;\n    let x: int32 = $;"),
            ["mid", "small"], ["big", "fl"]),
        new("a call after the values", InMain("    let s: Size = $;"), ["size", "origin", "mk"], ["apple", "count"]),

        // ---------------------------------------------------------------- members
        new("a member that is a field", InMain("    let b = Box { size = size, tag = \"t\" };\n    let q: Size = b.$;"), ["size", "resized"], ["tag"]),
        new("a member of a generic receiver", InMain("    let h = Holder<Size> { item = size, age = 1 };\n    let q: Size = h.$;"), ["item"], ["age"]),
        new("a variant after its enum", InMain("    let s: Shape = Shape.$;"), ["Dot", "Rect"], []),
    ];

    public static IEnumerable<object[]> Names => Table.Select(c => new object[] { c.Name });

    private static IReadOnlyList<CompletionItem> Items(string programWithCursor)
    {
        var offset = programWithCursor.IndexOf('$');
        Assert.True(offset >= 0, "the fixture has no '$' marking the cursor");
        var program = programWithCursor.Remove(offset, 1);
        var path = Path.Combine(AppContext.BaseDirectory, "ranking.lyr");

        var items = CompletionProvider.At(path, program, offset, Single.Options(path));
        Assert.NotNull(items);
        return items;
    }

    /// <summary>The labels in the order a client shows them.</summary>
    private static string[] Shown(IEnumerable<CompletionItem> items) => items
        .OrderBy(i => i.SortText, StringComparer.Ordinal)
        .ThenBy(i => i.Label, StringComparer.Ordinal)
        .Select(i => i.Label).ToArray();

    [Theory]
    [MemberData(nameof(Names))]
    public void The_names_that_fit_stand_first(string name)
    {
        var c = Table.Single(t => t.Name == name);
        var order = Shown(Items(c.Program));

        Assert.Equal(c.First, order.Take(c.First.Length).ToArray());
        foreach (var later in c.Later)
        {
            Assert.Contains(later, order);
            Assert.True(Array.IndexOf(order, later) >= c.First.Length, $"'{later}' stands at {Array.IndexOf(order, later)}");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Only_the_sort_text_changes(string name)
    {
        var c = Table.Single(t => t.Name == name);

        // a ranked item is today's sort text with its group in front
        foreach (var item in Items(c.Program))
            Assert.Matches("^[0-3][0-5]_" + Regex.Escape(item.Label) + "$", item.SortText!);
    }

    // ------------------------------------------------------------------ nothing to rank by

    private static void AssertUnranked(string program)
    {
        var items = Items(program);
        Assert.NotEmpty(items);
        foreach (var item in items)
        {
            Assert.Matches("^[0-5]_", item.SortText!);
            Assert.Null(item.Preselect);
        }
    }

    [Fact]
    public void A_statement_expects_nothing() => AssertUnranked(InMain("    $"));

    [Fact]
    public void An_untyped_let_expects_nothing() => AssertUnranked(InMain("    let n = $;"));

    [Fact]
    public void A_hole_of_an_f_string_expects_nothing() => AssertUnranked(InMain("    let s = f\"{$}\";"));

    [Fact]
    public void A_written_type_that_does_not_resolve_expects_nothing() => AssertUnranked(InMain("    let n: Missing = $;"));

    [Fact]
    public void A_type_parameter_expects_nothing() =>
        AssertUnranked("fn id<T>(v: T): T {\n    let y: T = $;\n    return y;\n}\n");

    [Fact]
    public void A_parameter_the_inference_has_not_answered_expects_nothing() =>
        AssertUnranked(InMain("    let _ = pair($);"));

    [Fact]
    public void A_position_with_no_expected_type_lists_what_it_listed_before()
    {
        var items = Items(Local("    let apple = \"a\";\n    let count = 3;\n    $"));
        var shown = items.OrderBy(i => i.SortText, StringComparer.Ordinal).Take(12)
            .Select(i => $"{i.SortText}|{i.Kind}|{i.Detail}").ToArray();

        Assert.True(NoExpectationBaseline.SequenceEqual(shown), string.Join("\n", shown.Select(l => $"        \"{l}\",")));
    }

    // ------------------------------------------------------------------ preselect

    private static string[] Preselected(string program) =>
        Items(program).Where(i => i.Preselect == true).Select(i => i.Label).ToArray();

    [Fact]
    public void The_only_local_that_fits_exactly_is_preselected_and_first()
    {
        var items = Items(InMain("    let _ = area($);"));
        Assert.Equal(["size"], Preselected(InMain("    let _ = area($);")));
        Assert.Equal("size", items.OrderBy(i => i.SortText, StringComparer.Ordinal).First().Label);
    }

    [Fact]
    public void A_parameter_that_fits_exactly_is_preselected() =>
        Assert.Equal(["size"], Preselected(Head + "fn pick(apple: string, size: Size): Size {\n    return $;\n}\n"));

    [Fact]
    public void Two_locals_that_fit_exactly_preselect_nothing() =>
        Assert.Empty(Preselected(Local("    let a = 1;\n    let b = 2;\n    let n: int = $;")));

    [Fact]
    public void No_name_that_fits_preselects_nothing() =>
        Assert.Empty(Preselected(Local("    let apple = \"x\";\n    let n: Size = $;")));

    [Fact]
    public void A_name_that_only_is_accepted_preselects_nothing() =>
        Assert.Empty(Preselected(Local("    let small: int8 = 1;\n    let x: int32 = $;")));

    [Fact]
    public void A_global_that_fits_beside_the_one_local_does_not_stop_the_preselect() =>
        Assert.Equal(["count"], Preselected(InMain("    let n: int = $;")));

    [Fact]
    public void A_member_is_never_preselected() =>
        Assert.Empty(Preselected(InMain("    let b = Box { size = size, tag = \"t\" };\n    let q: Size = b.$;")));

    // ------------------------------------------------------------------ what stays as it was

    [Fact]
    public void A_shorthand_variant_keeps_its_items()
    {
        var items = Items(InMain("    let s: Shape = .$;"));
        Assert.Contains(items, i => i.Label == "Dot");
        Assert.Contains(items, i => i.Label == "Rect");
        foreach (var item in items) Assert.Matches("^[0-5]_", item.SortText!);
    }

    [Fact]
    public void The_names_of_a_literals_fields_keep_their_items()
    {
        var items = Items(InMain("    let b = Size { w = 1, $ };"));
        Assert.Equal(["h"], items.Select(i => i.Label).ToArray());
        Assert.Matches("^[0-5]_", items[0].SortText!);
    }

    [Fact]
    public void Nothing_is_removed()
    {
        var ranked = Items(InMain("    let _ = area($);")).Select(i => i.Label).Order().ToArray();
        var plain = Items(InMain("    let _ = $;")).Select(i => i.Label).Order().ToArray();
        Assert.Equal(plain, ranked);
    }

    [Fact]
    public void Resolving_a_ranked_item_keeps_its_place()
    {
        var item = Items(InMain("    let _ = area($);")).Single(i => i.Label == "size");
        var resolved = CompletionProvider.Resolve(item);
        Assert.Equal(item.SortText, resolved.SortText);
        Assert.Equal(item.Label, resolved.Label);
    }
}
