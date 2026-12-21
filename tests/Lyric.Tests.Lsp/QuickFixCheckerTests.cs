namespace Lyric.Tests.Lsp;

/// <summary>
/// The conversions and receivers the checker names in words and now writes as edits. Each is applied to
/// the program it is offered for and the result checked again; each has its nearest case where nothing
/// is offered.
/// </summary>
public sealed partial class CodeActionTests
{
    [Fact]
    public async Task A_string_view_for_a_string_is_offered_to_string()
    {
        var (after, action) = await Repaired("pub fn f(v: StringView): string { let s: string = v; return s; }\nfn main(): void { }\n",
            "LYR-SEM0001", t => t.Contains(".toString()", StringComparison.Ordinal));
        Assert.Contains("let s: string = v.toString();", after);
        Assert.False(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task An_expression_that_is_no_name_is_put_in_parentheses_before_the_call_is_written()
    {
        var program = "pub fn f(v: StringView, w: StringView): string { return if (v.length() > 0) { v } else { w }; }\nfn main(): void { }\n";
        var (before, actions) = await ActionsFor(program);
        Assert.Contains("LYR-SEM0001", CodesOf(before));
        var action = actions.First(a => IsFor(a, "LYR-SEM0001") && TitleOf(a).Contains(".toString()", StringComparison.Ordinal));
        Assert.Contains(").toString()", ApplyEdits(program, action));
    }

    [Fact]
    public async Task A_view_for_an_array_is_offered_to_array()
    {
        var (after, _) = await Repaired("fn take(xs: int[]): int { return xs.length(); }\nfn main(): void { let arr: int[2] = [1, 2]; let _ = take(arr); }\n",
            "LYR-SEM0001", t => t.Contains(".toArray()", StringComparison.Ordinal));
        Assert.Contains("take(arr.toArray())", after);
    }

    [Fact]
    public async Task A_wider_integer_for_a_narrower_one_is_offered_the_cast()
    {
        var (after, _) = await Repaired("fn main(): void { var n = 300; let x: int8 = n; let _ = x; n = 1; }\n",
            "LYR-SEM0001", t => t == "cast explicitly with 'as int8'");
        Assert.Contains("let x: int8 = n as int8;", after);
    }

    [Fact]
    public async Task A_string_for_an_integer_is_offered_no_conversion()
    {
        await NotOffered("fn main(): void { let n: int = \"a\"; let _ = n; }\n", "LYR-SEM0001",
            t => t.Contains(" as ", StringComparison.Ordinal) || t.Contains(".to", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_array_handed_on_as_the_rest_is_offered_the_spread()
    {
        var (after, _) = await Repaired(
            "fn sum(base: int, xs: int...): int { return base + xs.length(); }\nfn main(): void { let a: int[] = [1, 2]; let _ = sum(0, a); }\n",
            "LYR-SEM0001", t => t.Contains("spread", StringComparison.Ordinal));
        Assert.Contains("sum(0, a...)", after);
    }

    [Fact]
    public async Task A_block_that_is_handed_a_place_is_offered_the_mark_on_its_parameter()
    {
        var (after, action) = await Repaired(
            "fn visit(&x: int, f: fn(&int) -> void): void { f(&x); }\nfn main(): void { var n = 1; visit(&n, (v: int) => { }); let _ = n; }\n",
            "LYR-SEM0157", t => t == "write '&v'");
        Assert.Contains("(&v: int)", after);
        Assert.True(action.GetProperty("isPreferred").GetBoolean());
    }

    [Fact]
    public async Task The_implicit_parameter_of_a_block_is_offered_no_mark()
    {
        await NotOffered(
            "fn visit(&x: int, f: fn(&int) -> void): void { f(&x); }\nfn main(): void { var n = 1; visit(&n) { it += 1; }; let _ = n; }\n",
            "LYR-SEM0157", t => t.StartsWith("write '&", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_field_named_without_its_receiver_is_offered_this()
    {
        var (after, _) = await Repaired("struct C { r: int, fn get(): int { return r; } }\nfn main(): void { }\n",
            "LYR-SEM0055", t => t == "write 'this.r'");
        Assert.Contains("return this.r;", after);
    }

    [Fact]
    public async Task A_method_called_without_its_receiver_is_offered_this()
    {
        var (after, _) = await Repaired("struct C { fn a(): int { return 1; } fn b(): int { return a(); } }\nfn main(): void { }\n",
            "LYR-SEM0055", t => t == "write 'this.a'");
        Assert.Contains("return this.a();", after);
    }

    [Fact]
    public async Task A_field_named_in_a_static_function_is_offered_no_this()
    {
        await NotOffered("struct C { r: int, static fn f(): int { return r; } }\nfn main(): void { }\n",
            "LYR-SEM0055", t => t.StartsWith("write 'this.", StringComparison.Ordinal));
    }
}
