using System.Text.Json;

namespace Lyric.Tests.Lsp;

/// <summary>
/// The names that fit the type a position expects stand first, in a module that imports from
/// another one, the same with the package seed and without it.
/// </summary>
public sealed partial class PackageSeedTests
{
    private const string RankedDep = """
        pub struct Dep {
            pub n: int,
            pub label: string,
            pub fn twice(): int { return this.n * 2; }
            pub fn named(): string { return this.label; }
        }
        pub fn make(): Dep { return Dep { n = 1, label = "l" }; }
        pub fn show(d: Dep): int { return d.n; }
        pub let base: Dep = Dep { n = 0, label = "b" };
        """;

    private const string RankedHead = "import app.dep { Dep, make, show, base };\n";

    private const string RankedLocals = "    let apple = \"a\";\n    let d = make();\n    let count = 3;\n";

    private static string RankedMain(string statement) =>
        RankedHead + "fn main(): int {\n" + RankedLocals + statement + "\n    return 0;\n}\n";

    /// <summary>The labels in the order a client shows them.</summary>
    private static string[] Order(Answer a) => a.Items
        .Select(i => JsonDocument.Parse(i).RootElement)
        .OrderBy(x => x.GetProperty("SortText").GetString(), StringComparer.Ordinal)
        .ThenBy(x => x.GetProperty("Label").GetString(), StringComparer.Ordinal)
        .Select(x => x.GetProperty("Label").GetString()!).ToArray();

    private void AssertRanked(string statement, string saved, string[] first, string[] later)
    {
        Write("dep", RankedDep);
        Write("main", RankedMain(saved));
        var (package, unit) = Analyse();
        Assert.True(package.Ok, string.Join("\n", package.Diagnostics.SortedSnapshot().Select(d => d.Code)));
        var (plain, seeded) = Both(package, unit, "main", RankedMain(statement));

        Assert.Equal(plain.Items, seeded.Items); // identical items, identical sort text
        Assert.Equal(0, seeded.Loaded);
        foreach (var answer in new[] { plain, seeded })
        {
            var order = Order(answer);
            Assert.Equal(first, order.Take(first.Length).ToArray());
            foreach (var label in later)
                Assert.True(Array.IndexOf(order, label) >= first.Length, $"'{label}' stands at {Array.IndexOf(order, label)}");
        }
    }

    [Fact]
    public void An_argument_ranks_a_local_and_a_global_of_another_module_by_the_parameter_type()
        => AssertRanked("    let _ = show($);", "    let _ = show(d);", ["d", "base", "make"], ["apple", "count"]);

    [Fact]
    public void A_typed_let_ranks_by_the_type_and_puts_a_function_of_another_module_after_the_values()
        => AssertRanked("    let n: int = $;", "    let n: int = count;", ["count", "main", "show"], ["apple", "d"]);

    [Fact]
    public void A_member_of_a_type_of_another_module_ranks_fields_and_methods_by_their_type()
        => AssertRanked("    let n: int = d.$;", "    let n: int = d.n;", ["n", "twice"], ["label", "named"]);

    [Fact]
    public void A_return_in_a_module_ranks_by_the_declared_result()
    {
        Write("dep", RankedDep);
        const string Body = "fn pick(apple: string, d: Dep, count: int): Dep {\n    return $;\n}\n";
        Write("main", RankedHead + Body.Replace("$", "d") + "fn main(): int { return 0; }\n");
        var (package, unit) = Analyse();
        Assert.True(package.Ok);
        var (plain, seeded) = Both(package, unit, "main", RankedHead + Body + "fn main(): int { return 0; }\n");

        Assert.Equal(plain.Items, seeded.Items);
        Assert.Equal(["d", "base", "make"], Order(seeded).Take(3).ToArray());
    }
}
